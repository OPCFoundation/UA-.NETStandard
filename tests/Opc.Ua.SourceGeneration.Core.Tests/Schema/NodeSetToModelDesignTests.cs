// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.SourceGeneration;
using Opc.Ua.Tests;

namespace Opc.Ua.Schema.Model.Tests
{
    /// <summary>
    /// Unit tests for the <see cref="NodeSetToModelDesign"/> importer. The tests
    /// use the small, self-contained <c>CrossModelTypes.NodeSet2.xml</c> resource
    /// so that the deterministic surface (node set detection, namespace loading and
    /// the constructor side effects) can be verified without pulling in the full UA
    /// base model.
    /// </summary>
    [TestFixture]
    [Category("ModelDesign")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class NodeSetToModelDesignTests
    {
        private const string OpcUaNamespaceUri = "http://opcfoundation.org/UA/";
        private const string CrossModelNamespaceUri = "http://test.org/UA/CrossModel/Types";

        private const string SameNamedArgumentsNamespaceUri =
            "http://test.org/UA/SameNamedMethodArguments/";

        private const string NodeSetResource = "CrossModelTypes.NodeSet2.xml";

        private const string SameNamedArgumentsResource =
            "SameNamedMethodArguments.NodeSet2.xml";

        private const string DesignResource = "TestDataDesign.xml";

        private const string ViewImportNodeSet = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                <NamespaceUris>
                    <Uri>http://test.org/UA/ViewImport/</Uri>
                </NamespaceUris>
                <Models>
                    <Model ModelUri="http://test.org/UA/ViewImport/"
                        PublicationDate="2026-08-12T00:00:00Z"
                        Version="1.0.0" />
                </Models>
                <Aliases>
                    <Alias Alias="HasSubtype">i=45</Alias>
                    <Alias Alias="HasTypeDefinition">i=40</Alias>
                    <Alias Alias="Organizes">i=35</Alias>
                </Aliases>
                <UAReferenceType NodeId="i=33" BrowseName="HierarchicalReferences" IsAbstract="true">
                    <DisplayName>HierarchicalReferences</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAReferenceType NodeId="i=35" BrowseName="Organizes">
                    <DisplayName>Organizes</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAObjectType NodeId="i=58" BrowseName="BaseObjectType">
                    <DisplayName>BaseObjectType</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                    </References>
                </UAObjectType>
                <UAObject NodeId="ns=1;s=Views" BrowseName="1:Views">
                    <DisplayName>Views</DisplayName>
                    <References>
                        <Reference ReferenceType="Organizes">ns=1;s=Views_Operations</Reference>
                        <Reference ReferenceType="Organizes">ns=1;s=Views_Engineering</Reference>
                        <Reference ReferenceType="HasTypeDefinition">i=58</Reference>
                    </References>
                </UAObject>
                <UAView NodeId="ns=1;s=Views_Operations"
                    BrowseName="1:Operations"
                    ParentNodeId="ns=1;s=Views"
                    ContainsNoLoops="true">
                    <DisplayName>Operations</DisplayName>
                    <References>
                        <Reference ReferenceType="Organizes" IsForward="false">i=87</Reference>
                    </References>
                </UAView>
                <UAView NodeId="ns=1;s=Views_Engineering"
                    BrowseName="1:Engineering"
                    ParentNodeId="ns=1;s=Views"
                    ContainsNoLoops="true">
                    <DisplayName>Engineering</DisplayName>
                    <References>
                        <Reference ReferenceType="Organizes" IsForward="false">i=87</Reference>
                    </References>
                </UAView>
            </UANodeSet>
            """;

        private const string ExtendedIdNodeSetTemplate = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                <NamespaceUris>
                    <Uri>http://test.org/UA/ExtendedId/</Uri>
                </NamespaceUris>
                <Models>
                    <Model ModelUri="http://test.org/UA/ExtendedId/"
                        PublicationDate="2026-08-12T00:00:00Z"
                        Version="1.0.0" />
                </Models>
                <Aliases>
                    <Alias Alias="HasSubtype">i=45</Alias>
                    <Alias Alias="HasTypeDefinition">i=40</Alias>
                    <Alias Alias="Organizes">i=35</Alias>
                </Aliases>
                <UAReferenceType NodeId="i=33" BrowseName="HierarchicalReferences" IsAbstract="true">
                    <DisplayName>HierarchicalReferences</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAReferenceType NodeId="i=35" BrowseName="Organizes">
                    <DisplayName>Organizes</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAObjectType NodeId="i=58" BrowseName="BaseObjectType">
                    <DisplayName>BaseObjectType</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                    </References>
                </UAObjectType>
                <UAObject NodeId="__NODEID__" BrowseName="1:ExtendedId">
                    <DisplayName>ExtendedId</DisplayName>
                    <References>
                        <Reference ReferenceType="Organizes" IsForward="false">i=85</Reference>
                        <Reference ReferenceType="HasTypeDefinition">i=58</Reference>
                    </References>
                </UAObject>
            </UANodeSet>
            """;

        private VirtualFileSystem m_fileSystem;

        [SetUp]
        public void SetUp()
        {
            m_fileSystem = new VirtualFileSystem();
        }

        [TearDown]
        public void TearDown()
        {
            m_fileSystem?.Dispose();
            m_fileSystem = null!;
        }

        [Test]
        public void IsNodeSetReturnsTrueForNodeSet()
        {
            bool result = NodeSetToModelDesign.IsNodeSet(m_fileSystem, ResourcePath(NodeSetResource));

            Assert.That(result, Is.True);
        }

        [Test]
        public void IsNodeSetReturnsFalseForDesignFile()
        {
            bool result = NodeSetToModelDesign.IsNodeSet(m_fileSystem, ResourcePath(DesignResource));

            Assert.That(result, Is.False);
        }

        [Test]
        public void IsNodeSetReturnsFalseForNonXmlContent()
        {
            const string path = "memory://garbage.txt";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes("just some text without any markup"));

            bool result = NodeSetToModelDesign.IsNodeSet(m_fileSystem, path);

            Assert.That(result, Is.False);
        }

        [Test]
        public void IsNodeSetNullFileSystemThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => NodeSetToModelDesign.IsNodeSet(null!, ResourcePath(NodeSetResource)));
            Assert.That(ex.ParamName, Is.EqualTo("fileSystem"));
        }

        [Test]
        public void IsNodeSetNullFilePathThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => NodeSetToModelDesign.IsNodeSet(m_fileSystem, null!));
            Assert.That(ex.ParamName, Is.EqualTo("filePath"));
        }

        [Test]
        public void LoadNamespacesReturnsModelAndDependencyNamespaces()
        {
            List<Namespace> namespaces = NodeSetToModelDesign.LoadNamespaces(
                m_fileSystem, ResourcePath(NodeSetResource));

            Assert.That(namespaces, Has.Count.EqualTo(2));

            Namespace opcUa = namespaces.Single(x => x.Value == OpcUaNamespaceUri);
            Namespace crossModel = namespaces.Single(x => x.Value == CrossModelNamespaceUri);

            Assert.That(opcUa.Name, Is.EqualTo("OpcUa"));
            Assert.That(opcUa.Prefix, Is.EqualTo("Opc.Ua"));
            Assert.That(crossModel.Name, Is.EqualTo("testorgUACrossModelTypes"));
            Assert.That(crossModel.Prefix, Is.EqualTo("test.org.UA.CrossModel.Types"));
        }

        [Test]
        public void LoadNamespacesNullFileSystemThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => NodeSetToModelDesign.LoadNamespaces(null!, ResourcePath(NodeSetResource)));
            Assert.That(ex.ParamName, Is.EqualTo("fileSystem"));
        }

        [Test]
        public void LoadNamespacesNullFilePathThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => NodeSetToModelDesign.LoadNamespaces(m_fileSystem, null!));
            Assert.That(ex.ParamName, Is.EqualTo("filePath"));
        }

        [Test]
        public void ConstructorRegistersNamespacesInSettings()
        {
            var settings = new NodeSetReaderSettings();

            NodeSetToModelDesign importer = new(
                m_fileSystem, ResourcePath(NodeSetResource), settings, CreateTelemetry());

            Assert.That(importer, Is.Not.Null);
            Assert.That(settings.NamespaceUris.Count, Is.EqualTo(2));
            Assert.That(settings.NamespaceUris.GetString(0), Is.EqualTo(OpcUaNamespaceUri));
            Assert.That(settings.NamespaceUris.GetString(1), Is.EqualTo(CrossModelNamespaceUri));
            Assert.That(settings.NamespaceTables, Has.Count.EqualTo(1));
            Assert.That(settings.NamespaceTables.ContainsKey(CrossModelNamespaceUri), Is.True);
            Assert.That(settings.NamespaceTables[CrossModelNamespaceUri], Is.EqualTo([CrossModelNamespaceUri]));
        }

        [Test]
        public void ConstructorNullFilePathThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => new NodeSetToModelDesign(
                    m_fileSystem, null!, new NodeSetReaderSettings(), CreateTelemetry()));
            Assert.That(ex.ParamName, Is.EqualTo("filePath"));
        }

        [Test]
        public void ConstructorNullSettingsThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => new NodeSetToModelDesign(
                    m_fileSystem, ResourcePath(NodeSetResource), null!, CreateTelemetry()));
            Assert.That(ex.ParamName, Is.EqualTo("settings"));
        }

        [Test]
        public void ConstructorNullFileSystemThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => new NodeSetToModelDesign(
                    null!, ResourcePath(NodeSetResource), new NodeSetReaderSettings(), CreateTelemetry()));
            Assert.That(ex.ParamName, Is.EqualTo("fileSystem"));
        }

        [Test]
        public void ImportWithoutBaseModelThrowsInvalidDataException()
        {
            var settings = new NodeSetReaderSettings();
            NodeSetToModelDesign importer = new(
                m_fileSystem, ResourcePath(NodeSetResource), settings, CreateTelemetry());

            InvalidDataException ex = Assert.Throws<InvalidDataException>(
                () => importer.Import("Test", "CrossModel"));
            Assert.That(ex.Message, Does.Contain("WidgetType"));
        }

        [Test]
        public void ImportPreservesSameNamedInputAndOutputArgumentNames()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            string path = ResourcePath(SameNamedArgumentsResource);
            var nodesets = new NodesetFileCollection(
                [(path, new NodesetFileOptions())],
                [],
                m_fileSystem,
                telemetry);
            List<string> designFiles = nodesets.GetDesignFileListForModel(
                SameNamedArgumentsNamespaceUri,
                out _)!;
            Assert.That(designFiles, Is.Not.Null);

            IFileSystem fileSystem = typeof(Generators).Assembly
                .AsFileSystem("Opc.Ua.SourceGeneration.Design")
                .WithFallback(m_fileSystem);
            IModelDesign model = fileSystem.OpenModelDesign(
                new DesignFileCollection { Targets = designFiles },
                [],
                telemetry,
                useAllowSubtypes: false);
            MethodDesign method = model.GetNodeDesigns()
                .OfType<MethodDesign>()
                .Single(x => x.SymbolicName?.Name == "RoundTripMethodType");
            string[] expectedInputNames =
            [
                "Foo",
                "foo",
                "Class",
                "VersionId",
                "Await",
                "Ct",
                "cT",
                "CancellationToken",
                "Context",
                "ObjectId",
                "Method",
                "InputArguments",
                "Results",
                "_result",
                "_foo",
                "_",
                "Nameof",
                "__arglist",
                "__makeref",
                "__reftype",
                "__refvalue"
            ];
            string[] expectedOutputNames =
            [
                "VersionId",
                "class",
                "Changed",
                "OutputArguments",
                "ServiceResult",
                "Quote\"Name",
                "Back\\Slash",
                "Line\nBreak",
                "Δelta雪",
                "Foo",
                "RoundTripMethodStateResult",
                "Next\u0085Line",
                "Line\u2028Separator",
                "Paragraph\u2029Separator"
            ];

            Assert.Multiple(() =>
            {
                Assert.That(method.InputArguments, Has.Length.EqualTo(expectedInputNames.Length));
                Assert.That(
                    method.InputArguments.Select(argument => argument.Name),
                    Is.EqualTo(expectedInputNames));
                Assert.That(method.OutputArguments, Has.Length.EqualTo(expectedOutputNames.Length));
                Assert.That(
                    method.OutputArguments.Select(argument => argument.Name),
                    Is.EqualTo(expectedOutputNames));
            });
        }

        /// <summary>
        /// Verifies importing views as top-level nodes keeps their organizing folder references.
        /// </summary>
        [Test]
        public void ImportPreservesFolderOrganizesReferencesToViews()
        {
            const string path = "memory://ViewImport.NodeSet2.xml";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(ViewImportNodeSet));

            var settings = new NodeSetReaderSettings();
            NodeSetToModelDesign importer = new(
                m_fileSystem,
                path,
                settings,
                CreateTelemetry());

            ModelDesign model = importer.Import("ViewImport", "ViewImport");
            ObjectDesign viewsFolder = model.Items
                .OfType<ObjectDesign>()
                .Single(x => x.SymbolicName?.Name == "Views");
            string[] expectedViews = ["Operations", "Engineering"];

            Assert.Multiple(() =>
            {
                Assert.That(model.Items.OfType<ViewDesign>().Select(x => x.SymbolicName?.Name), Is.EquivalentTo(
                    expectedViews));
                Assert.That(viewsFolder.Children?.Items, Is.Null.Or.Empty);
                Assert.That(viewsFolder.References, Has.Length.EqualTo(2));
                Assert.That(viewsFolder.References.Select(x => x.ReferenceType.Name), Is.All.EqualTo("Organizes"));
                Assert.That(viewsFolder.References.Select(x => x.IsInverse), Is.All.False);
                Assert.That(viewsFolder.References.Select(x => x.TargetId.Name), Is.EquivalentTo(
                    expectedViews));
            });
        }

        /// <summary>
        /// Verifies that Guid identifiers (OPC 10000-3 5.2.2) are imported into the
        /// model design instead of being dropped.
        /// </summary>
        [TestCase("09087e75-8e5e-499b-954f-f2a9603db28a")]
        [TestCase("00000000-0000-0000-0000-000000000000")]
        public void ImportGuidNodeIdKeepsIdentifier(string guid)
        {
            ObjectDesign node = ImportNodeWithIdentifier("ns=1;g=" + guid);

            Assert.Multiple(() =>
            {
                Assert.That(node.GuidIdSpecified, Is.True);
                Assert.That(node.GuidId, Is.EqualTo(Guid.Parse(guid)));
                Assert.That(node.NumericIdSpecified, Is.False);
                Assert.That(node.StringId, Is.Null);
                Assert.That(node.OpaqueId, Is.Null);
            });
        }

        /// <summary>
        /// Verifies that opaque identifiers (OPC 10000-3 5.2.2) are imported into the
        /// model design instead of being dropped.
        /// </summary>
        [Test]
        public void ImportOpaqueNodeIdKeepsIdentifier()
        {
            const string base64 = "M/RbKBsRVkePCePcx24oRA==";

            ObjectDesign node = ImportNodeWithIdentifier("ns=1;b=" + base64);

            Assert.Multiple(() =>
            {
                Assert.That(node.OpaqueId, Is.EqualTo(Convert.FromBase64String(base64)));
                Assert.That(node.NumericIdSpecified, Is.False);
                Assert.That(node.GuidIdSpecified, Is.False);
                Assert.That(node.StringId, Is.Null);
            });
        }

        private ObjectDesign ImportNodeWithIdentifier(string nodeId)
        {
            const string path = "memory://ExtendedId.NodeSet2.xml";
            m_fileSystem.Add(
                path,
                Encoding.UTF8.GetBytes(
                    ExtendedIdNodeSetTemplate.Replace(
                        "__NODEID__",
                        nodeId,
                        StringComparison.Ordinal)));

            var settings = new NodeSetReaderSettings();
            NodeSetToModelDesign importer = new(
                m_fileSystem,
                path,
                settings,
                CreateTelemetry());

            ModelDesign model = importer.Import("ExtendedId", "ExtendedId");

            return model.Items
                .OfType<ObjectDesign>()
                .Single(x => x.SymbolicName?.Name == "ExtendedId");
        }

        [Test]
        public void TypeSymbolicNameUsesNodeIdNamespace()
        {
            var symbolicId = new XmlQualifiedName(
                "GroundControlPointDataType",
                "http://opcfoundation.org/UA/GPOS/");
            var symbolicName = new XmlQualifiedName(
                "GroundControlPointDataType",
                "http://opcfoundation.org/UA/RSL/");

            XmlQualifiedName normalized = NodeSetToModelDesign.NormalizeSymbolicNameNamespace(
                new UADataType(),
                symbolicId,
                symbolicName)!;

            Assert.That(normalized!.Name, Is.EqualTo(symbolicName.Name));
            Assert.That(normalized.Namespace, Is.EqualTo(symbolicId.Namespace));
        }

        [Test]
        public void InstanceSymbolicNameKeepsBrowseNameNamespace()
        {
            var symbolicId = new XmlQualifiedName(
                "Position",
                "http://opcfoundation.org/UA/GPOS/");
            var symbolicName = new XmlQualifiedName(
                "Position",
                "http://opcfoundation.org/UA/RSL/");

            XmlQualifiedName normalized = NodeSetToModelDesign.NormalizeSymbolicNameNamespace(
                new UAVariable(),
                symbolicId,
                symbolicName)!;
            Assert.That(normalized, Is.SameAs(symbolicName));
            Assert.That(normalized, Is.SameAs(symbolicName));
        }

        /// <summary>
        /// Regression: a NodeSet without a &lt;Models&gt; entry crashed with an
        /// unexplained NullReferenceException inside the constructor. It is
        /// reported as the malformed input it is.
        /// </summary>
        [Test]
        public void ConstructorNodeSetWithoutModelsThrowsInvalidDataException()
        {
            const string path = "memory://NoModels.NodeSet2.xml";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(NoModelsNodeSet));

            InvalidDataException ex = Assert.Throws<InvalidDataException>(
                () => new NodeSetToModelDesign(
                    m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry()));

            Assert.That(ex.Message, Does.Contain("Models"));
        }

        /// <summary>
        /// Regression: an instance node carrying neither a ParentNodeId nor a
        /// &lt;References&gt; element - both optional in the schema - crashed the
        /// import with a NullReferenceException. Such a node has no type
        /// definition either, so it is reported as the malformed input it is.
        /// </summary>
        [Test]
        public void ImportInstanceWithoutParentOrReferencesReportsTheNode()
        {
            const string path = "memory://NoReferences.NodeSet2.xml";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(NoReferencesNodeSet));

            NodeSetToModelDesign importer = new(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());

            InvalidDataException ex = Assert.Throws<InvalidDataException>(
                () => importer.Import("NoRefs", "NoRefs"));

            Assert.That(ex.Message, Does.Contain("Orphan"));
        }

        /// <summary>
        /// An instance with references but no ParentNodeId and no inverse
        /// hierarchical reference imports as a top-level node.
        /// </summary>
        [Test]
        public void ImportInstanceWithoutParentImportsAsTopLevelNode()
        {
            const string path = "memory://NoParent.NodeSet2.xml";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(NoParentNodeSet));

            NodeSetToModelDesign importer = new(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());

            ModelDesign? model = null;
            Assert.DoesNotThrow(() => model = importer.Import("NoParent", "NoParent"));
            Assert.That(
                model!.Items.Select(x => x.SymbolicName?.Name),
                Does.Contain("Orphan"));
        }

        /// <summary>
        /// A ParentNodeId chain that loops back used to recurse until the
        /// compiler's stack overflowed, which killed the build host. It is now
        /// reported as invalid input.
        /// </summary>
        [TestCase("<UAObject NodeId=\"ns=1;i=1\" BrowseName=\"1:A\" ParentNodeId=\"ns=1;i=1\">" +
            "<DisplayName>A</DisplayName>" +
            TypeDefinitionReference +
            "</UAObject>")]
        [TestCase("<UAObject NodeId=\"ns=1;i=1\" BrowseName=\"1:A\" ParentNodeId=\"ns=1;i=2\">" +
            "<DisplayName>A</DisplayName>" +
            TypeDefinitionReference +
            "</UAObject>" +
            "<UAObject NodeId=\"ns=1;i=2\" BrowseName=\"1:B\" ParentNodeId=\"ns=1;i=1\">" +
            "<DisplayName>B</DisplayName>" +
            TypeDefinitionReference +
            "</UAObject>")]
        public void ImportParentNodeIdCycleReportsTheCycle(string nodes)
        {
            NodeSetToModelDesign importer = CreateImporter("ParentCycle", nodes);

            InvalidDataException ex = Assert.Throws<InvalidDataException>(
                () => importer.Import("ParentCycle", "ParentCycle"));

            Assert.That(ex.Message, Does.Contain("cycle"));
        }

        /// <summary>
        /// A ParentNodeId chain deeper than the limit is rejected instead of
        /// recursing once per level.
        /// </summary>
        [Test]
        public void ImportParentNodeIdChainAboveLimitIsRejected()
        {
            var nodes = new StringBuilder();
            nodes.Append("<UAObject NodeId=\"ns=1;i=1\" BrowseName=\"1:o1\"><DisplayName>o1</DisplayName>")
                .Append(TypeDefinitionReference).Append("</UAObject>");
            for (int ii = 2; ii <= NodeSetToModelDesign.MaxParentDepth + 2; ii++)
            {
                nodes.Append(CoreUtils.Format(
                    "<UAObject NodeId=\"ns=1;i={0}\" BrowseName=\"1:o{0}\" ParentNodeId=\"ns=1;i={1}\">" +
                    "<DisplayName>o{0}</DisplayName>{2}</UAObject>",
                    ii,
                    ii - 1,
                    TypeDefinitionReference));
            }
            NodeSetToModelDesign importer = CreateImporter("DeepParents", nodes.ToString());

            InvalidDataException ex = Assert.Throws<InvalidDataException>(
                () => importer.Import("DeepParents", "DeepParents"));

            Assert.That(ex.Message, Does.Contain(
                NodeSetToModelDesign.MaxParentDepth.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// A ValueRank without ArrayDimensions sizes the imported dimension
        /// list; a huge value from the file used to allocate gigabytes. Ranks
        /// above the stack's matrix rank limit are rejected.
        /// </summary>
        [TestCase(400000000)]
        [TestCase(int.MaxValue)]
        [TestCase(NodeSetToModelDesign.MaxValueRank + 1)]
        public void ImportValueRankAboveLimitIsRejected(int valueRank)
        {
            NodeSetToModelDesign importer = CreateImporter(
                "HugeRank",
                CoreUtils.Format(
                    "<UAVariable NodeId=\"ns=1;i=1\" BrowseName=\"1:V\" DataType=\"i=11\" ValueRank=\"{0}\">" +
                    "<DisplayName>V</DisplayName><References>" +
                    "<Reference ReferenceType=\"HasTypeDefinition\">i=63</Reference>" +
                    "</References></UAVariable>" +
                    VariableTypeNodes,
                    valueRank));

            InvalidDataException ex = Assert.Throws<InvalidDataException>(
                () => importer.Import("HugeRank", "HugeRank"));

            Assert.That(ex.Message, Does.Contain("ValueRank"));
        }

        /// <summary>
        /// The largest supported rank still imports with one unknown-length
        /// dimension per rank.
        /// </summary>
        [Test]
        public void ImportValueRankAtLimitImportsDimensions()
        {
            NodeSetToModelDesign importer = CreateImporter(
                "MaxRank",
                CoreUtils.Format(
                    "<UAVariable NodeId=\"ns=1;i=1\" BrowseName=\"1:V\" DataType=\"i=11\" ValueRank=\"{0}\">" +
                    "<DisplayName>V</DisplayName><References>" +
                    "<Reference ReferenceType=\"HasTypeDefinition\">i=63</Reference>" +
                    "</References></UAVariable>" +
                    VariableTypeNodes,
                    NodeSetToModelDesign.MaxValueRank));

            ModelDesign model = importer.Import("MaxRank", "MaxRank");

            var variable = (VariableDesign)model.Items.Single(x => x.SymbolicName?.Name == "V");
            Assert.That(
                variable.ArrayDimensions.Split(','),
                Has.Length.EqualTo(NodeSetToModelDesign.MaxValueRank));
        }

        private NodeSetToModelDesign CreateImporter(string name, string nodes)
        {
            string path = "memory://" + name + ".NodeSet2.xml";
            string nodeSet =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<UANodeSet xmlns=\"http://opcfoundation.org/UA/2011/03/UANodeSet.xsd\">" +
                "<NamespaceUris><Uri>http://test.org/UA/" +
                name +
                "/</Uri></NamespaceUris>" +
                "<Models><Model ModelUri=\"http://test.org/UA/" +
                name +
                "/\" " +
                "PublicationDate=\"2026-08-12T00:00:00Z\" Version=\"1.0.0\" /></Models>" +
                "<Aliases><Alias Alias=\"HasSubtype\">i=45</Alias>" +
                "<Alias Alias=\"HasTypeDefinition\">i=40</Alias></Aliases>" +
                nodes +
                "</UANodeSet>";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(nodeSet));
            return new NodeSetToModelDesign(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());
        }

        private const string VariableTypeNodes =
            "<UADataType NodeId=\"i=11\" BrowseName=\"Double\"><DisplayName>Double</DisplayName><References>" +
            "<Reference ReferenceType=\"HasSubtype\" IsForward=\"false\">i=11</Reference></References></UADataType>" +
            "<UAVariableType NodeId=\"i=63\" BrowseName=\"BaseDataVariableType\" DataType=\"i=11\" ValueRank=\"-2\">" +
            "<DisplayName>BaseDataVariableType</DisplayName><References>" +
            "<Reference ReferenceType=\"HasSubtype\" IsForward=\"false\">i=63</Reference>" +
            "</References></UAVariableType>";

        private const string TypeDefinitionReference =
            "<References><Reference ReferenceType=\"HasTypeDefinition\">i=58</Reference></References>";

        /// <summary>
        /// Regression: <c>AccessRestrictions="0"</c> means "no restrictions", but
        /// the mapping fell through its switch and returned EncryptionRequired,
        /// so an unrestricted node was imported as an encrypted one.
        /// </summary>
        [Test]
        [Category("SecurityRegression")]
        public void SecurityR43ImportZeroAccessRestrictionsPreservesExplicitOverride()
        {
            const string path = "memory://ZeroRestrictions.NodeSet2.xml";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(ZeroAccessRestrictionsNodeSet));

            NodeSetToModelDesign importer = new(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());

            ModelDesign model = importer.Import("Restrictions", "Restrictions");
            NodeDesign node = model.Items
                .Single(x => x.SymbolicName?.Name == "Unrestricted");

            Assert.That(
                node.AccessRestrictionsSpecified,
                Is.True,
                "an explicit empty mask must override inherited restrictions without becoming unspecified");
            Assert.That(
                node.AccessRestrictions,
                Is.EqualTo(AccessRestrictions.None));
        }

        /// <summary>
        /// Runtime and generated paths select the same owning-model default without replacing explicit zero.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("SecurityRegression")]
        public void SecurityR09GeneratedModelDefaultsRespectExplicitNodeOverrides(bool explicitOverride)
        {
            const string path = "memory://ModelDefaults.NodeSet2.xml";
            string xml = ZeroAccessRestrictionsNodeSet.Replace(
                "Version=\"1.0.0\" />",
                """
                Version="1.0.0" AccessRestrictions="2">
                  <RolePermissions><RolePermission Permissions="32">i=15704</RolePermission></RolePermissions>
                </Model>
                """,
                StringComparison.Ordinal);
            if (!explicitOverride)
            {
                xml = xml.Replace("AccessRestrictions=\"0\"", string.Empty, StringComparison.Ordinal);
            }
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(xml));
            NodeSetToModelDesign importer = new(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());

            NodeDesign node = importer.Import("Restrictions", "Restrictions").Items
                .Single(item => item.SymbolicName?.Name == "Unrestricted");

            Assert.Multiple(() =>
            {
                Assert.That(node.AccessRestrictionsSpecified, Is.True);
                Assert.That(node.AccessRestrictions,
                    Is.EqualTo(explicitOverride ? AccessRestrictions.None : AccessRestrictions.EncryptionRequired));
                Assert.That(node.RolePermissions.RolePermission, Has.Length.EqualTo(1));
                Assert.That(ExpandedNodeId.Parse(node.RolePermissions.RolePermission.Single().RoleId).InnerNodeId,
                    Is.EqualTo(new NodeId(15704u)));
                Assert.That(node.RolePermissions.RolePermission.Single().Permission,
                    Is.EqualTo(new[] { Permissions.Read }));
            });
        }

        /// <summary>
        /// A real restriction mask is still imported.
        /// </summary>
        [Test]
        public void ImportEncryptionAccessRestrictionsIsPreserved()
        {
            const string path = "memory://EncryptionRestrictions.NodeSet2.xml";
            m_fileSystem.Add(
                path,
                Encoding.UTF8.GetBytes(
                    ZeroAccessRestrictionsNodeSet.Replace(
                        "AccessRestrictions=\"0\"",
                        "AccessRestrictions=\"2\"",
                        StringComparison.Ordinal)));

            NodeSetToModelDesign importer = new(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());

            ModelDesign model = importer.Import("Restrictions", "Restrictions");
            NodeDesign node = model.Items
                .Single(x => x.SymbolicName?.Name == "Unrestricted");

            Assert.That(node.AccessRestrictionsSpecified, Is.True);
            Assert.That(
                node.AccessRestrictions,
                Is.EqualTo(AccessRestrictions.EncryptionRequired));
        }

        /// <summary>
        /// Regression: making the empty mask unspecified must not also drop a
        /// real restriction that happens to carry a bit the design schema cannot
        /// name. A mask of EncryptionRequired plus a reserved bit matches no case
        /// in the switch, and returning "unspecified" there would publish an
        /// encryption-required node with no protection at all.
        /// </summary>
        [Test]
        public void ImportUnknownAccessRestrictionBitStaysRestricted()
        {
            const string path = "memory://UnknownRestrictions.NodeSet2.xml";

            // 0x02 EncryptionRequired | 0x10 (reserved / vendor bit).
            m_fileSystem.Add(
                path,
                Encoding.UTF8.GetBytes(
                    ZeroAccessRestrictionsNodeSet.Replace(
                        "AccessRestrictions=\"0\"",
                        "AccessRestrictions=\"18\"",
                        StringComparison.Ordinal)));

            NodeSetToModelDesign importer = new(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());

            ModelDesign model = importer.Import("Restrictions", "Restrictions");
            NodeDesign node = model.Items
                .Single(x => x.SymbolicName?.Name == "Unrestricted");

            Assert.That(
                node.AccessRestrictionsSpecified,
                Is.True,
                "an unrecognised combination must stay fail-closed");
            Assert.That(
                node.AccessRestrictions,
                Is.EqualTo(AccessRestrictions.SessionWithEncryptionRequired));
        }

        private const string NoModelsNodeSet = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                <NamespaceUris>
                    <Uri>http://test.org/UA/NoModels/</Uri>
                </NamespaceUris>
                <UAObjectType NodeId="i=58" BrowseName="BaseObjectType">
                    <DisplayName>BaseObjectType</DisplayName>
                </UAObjectType>
            </UANodeSet>
            """;

        /// <summary>
        /// Regression: the non-hierarchical fallback was repointed from the child
        /// (where it never matched) to the parent, which made it reachable - and
        /// it ran before the child's own inverse hierarchical reference was
        /// considered. A parent that also declares a non-hierarchical forward
        /// reference to its child therefore had the child classified as
        /// non-hierarchical and dropped out of its Children entirely.
        /// </summary>
        [Test]
        public void ImportChildWithNonHierarchicalParentReferenceIsStillLinked()
        {
            const string path = "memory://MixedRefs.NodeSet2.xml";
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(MixedReferencesNodeSet));

            NodeSetToModelDesign importer = new(
                m_fileSystem, path, new NodeSetReaderSettings(), CreateTelemetry());

            ModelDesign model = importer.Import("MixedRefs", "MixedRefs");
            NodeDesign parent = model.Items
                .Single(x => x.SymbolicName?.Name == "ParentType");

            Assert.That(parent.Children?.Items, Is.Not.Null, "the child must be linked");
            Assert.That(
                parent.Children.Items.Select(x => x.SymbolicName?.Name),
                Does.Contain("Child"),
                "the child's inverse HasComponent outranks the parent's " +
                "non-hierarchical forward reference");
        }

        [TestCase("HasComponent", "i=47", true)]
        [TestCase("HasComponent", "i=47", false)]
        [TestCase("HasOrderedComponent", "i=49", true)]
        [TestCase("HasOrderedComponent", "i=49", false)]
        [TestCase("HasAddIn", "i=17603", true)]
        [TestCase("HasAddIn", "i=17603", false)]
        [TestCase("Organizes", "i=35", true)]
        [TestCase("Organizes", "i=35", false)]
        [TestCase("CustomComponent", "ns=1;s=ExtraReference", true)]
        [TestCase("CustomComponent", "ns=1;s=ExtraReference", false)]
        public void ImportHierarchicalReferencesPreservesNonChildLinks(
            string referenceType,
            string referenceTypeId,
            bool forward)
        {
            const string path = "memory://HierarchicalReferences.NodeSet2.xml";
            string extraReference = referenceType == "HasComponent" ? string.Empty : $$"""
                <UAReferenceType NodeId="{{referenceTypeId}}"
                    BrowseName="{{(referenceType == "CustomComponent" ? "1:" : string.Empty)}}{{referenceType}}">
                    <DisplayName>{{referenceType}}</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype"
                            IsForward="false">{{(referenceType == "Organizes" ? "i=33" : "i=47")}}</Reference>
                    </References>
                </UAReferenceType>
                """;
            string nodeSet = MixedReferencesNodeSet.Replace(
                "</UANodeSet>",
                $$"""
                    {{extraReference}}
                    <UAObject NodeId="ns=1;s=Source" BrowseName="1:Source"
                        ParentNodeId="ns=1;s=ParentType">
                        <DisplayName>Source</DisplayName>
                        <References>
                            <Reference ReferenceType="HasTypeDefinition">i=58</Reference>
                            <Reference ReferenceType="HasComponent" IsForward="false">ns=1;s=ParentType</Reference>
                            <Reference ReferenceType="{{referenceTypeId}}"
                                IsForward="{{(forward ? "true" : "false")}}">ns=1;s=Child</Reference>
                        </References>
                    </UAObject>
                </UANodeSet>
                """,
                StringComparison.Ordinal);
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(nodeSet));
            var settings = new NodeSetReaderSettings();
            NodeSetToModelDesign importer = new(m_fileSystem, path, settings, CreateTelemetry());

            importer.Import("MixedRefs", "MixedRefs");

            NodeDesign parent = settings.NodesById[new NodeId("ParentType", 1)];
            NodeDesign source = settings.NodesById[new NodeId("Source", 1)];
            NodeDesign target = settings.NodesById[new NodeId("Child", 1)];
            Assert.That(source.References, Is.Not.Null, "The non-child hierarchical reference was dropped.");
            Assert.Multiple(() =>
            {
                Assert.That(source.References, Has.Length.EqualTo(1));
                Assert.That(source.Parent, Is.SameAs(parent));
                Assert.That(target.Parent, Is.SameAs(parent));
                Assert.That(parent.Children.Items, Has.Length.EqualTo(2));
                Assert.That(source.Children?.Items, Is.Null.Or.Empty);
            });
            Reference reference = source.References.Single();
            Assert.Multiple(() =>
            {
                Assert.That(reference.ReferenceType.Name, Is.EqualTo(referenceType));
                Assert.That(reference.IsInverse, Is.EqualTo(!forward));
                Assert.That(reference.TargetId, Is.EqualTo(target.SymbolicId));
                Assert.That(reference.TargetNode, Is.SameAs(target));
                Assert.That(reference.SourceNode, Is.SameAs(source));
            });
        }

        [Test]
        public void ImportHierarchicalReferencesOnlySuppressesExactChildRelationship()
        {
            const string path = "memory://ParallelReferences.NodeSet2.xml";
            string nodeSet = MixedReferencesNodeSet.Replace(
                """<Reference ReferenceType="HasCondition">ns=1;s=Child</Reference>""",
                """
                <Reference ReferenceType="HasComponent">ns=1;s=Child</Reference>
                <Reference ReferenceType="i=49">ns=1;s=Child</Reference>
                """,
                StringComparison.Ordinal).Replace(
                """<Reference ReferenceType="HasComponent" IsForward="false">ns=1;s=ParentType</Reference>""",
                """
                <Reference ReferenceType="HasComponent" IsForward="false">ns=1;s=ParentType</Reference>
                <Reference ReferenceType="i=49" IsForward="false">ns=1;s=ParentType</Reference>
                """,
                StringComparison.Ordinal).Replace(
                "</UANodeSet>",
                """
                    <UAReferenceType NodeId="i=49" BrowseName="HasOrderedComponent">
                        <DisplayName>HasOrderedComponent</DisplayName>
                        <References>
                            <Reference ReferenceType="HasSubtype" IsForward="false">i=47</Reference>
                        </References>
                    </UAReferenceType>
                </UANodeSet>
                """,
                StringComparison.Ordinal);
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(nodeSet));
            var settings = new NodeSetReaderSettings();
            NodeSetToModelDesign importer = new(m_fileSystem, path, settings, CreateTelemetry());

            importer.Import("MixedRefs", "MixedRefs");

            NodeDesign parent = settings.NodesById[new NodeId("ParentType", 1)];
            var child = (InstanceDesign)settings.NodesById[new NodeId("Child", 1)];
            Assert.Multiple(() =>
            {
                Assert.That(child.Parent, Is.SameAs(parent));
                Assert.That(child.ReferenceType.Name, Is.EqualTo("HasOrderedComponent"));
                Assert.That(parent.Children.Items, Has.Length.EqualTo(1));
                Assert.That(parent.Children.Items[0], Is.SameAs(child));
                Assert.That(parent.References, Is.Not.Null);
                Assert.That(child.References, Is.Not.Null);
            });
            Reference forward = parent.References.Single();
            Reference inverse = child.References.Single();
            Assert.Multiple(() =>
            {
                Assert.That(forward.ReferenceType.Name, Is.EqualTo("HasComponent"));
                Assert.That(forward.IsInverse, Is.False);
                Assert.That(forward.TargetId, Is.EqualTo(child.SymbolicId));
                Assert.That(inverse.ReferenceType, Is.EqualTo(forward.ReferenceType));
                Assert.That(inverse.IsInverse, Is.True);
                Assert.That(inverse.TargetId, Is.EqualTo(parent.SymbolicId));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ImportHierarchicalReferencesKeepsImplicitChildren(bool inferParent)
        {
            const string path = "memory://ImplicitReferences.NodeSet2.xml";
            string nodeSet = MixedReferencesNodeSet.Replace(
                """<Reference ReferenceType="HasCondition">ns=1;s=Child</Reference>""",
                """<Reference ReferenceType="HasComponent">ns=1;s=Child</Reference>""",
                StringComparison.Ordinal);
            if (inferParent)
            {
                nodeSet = nodeSet.Replace(
                    "ParentNodeId=\"ns=1;s=ParentType\"",
                    string.Empty,
                    StringComparison.Ordinal);
            }
            m_fileSystem.Add(path, Encoding.UTF8.GetBytes(nodeSet));
            var settings = new NodeSetReaderSettings();
            NodeSetToModelDesign importer = new(m_fileSystem, path, settings, CreateTelemetry());

            importer.Import("MixedRefs", "MixedRefs");

            NodeDesign parent = settings.NodesById[new NodeId("ParentType", 1)];
            var child = (InstanceDesign)settings.NodesById[new NodeId("Child", 1)];
            Assert.Multiple(() =>
            {
                Assert.That(child.Parent, Is.SameAs(parent));
                Assert.That(child.ReferenceType, Is.EqualTo(new XmlQualifiedName("HasComponent", OpcUaNamespaceUri)));
                Assert.That(parent.Children.Items, Has.Length.EqualTo(1));
                Assert.That(parent.Children.Items[0], Is.SameAs(child));
                Assert.That(parent.References, Is.Null.Or.Empty);
                Assert.That(child.References, Is.Null.Or.Empty);
            });
        }

        private const string MixedReferencesNodeSet = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                <NamespaceUris>
                    <Uri>http://test.org/UA/MixedRefs/</Uri>
                </NamespaceUris>
                <Models>
                    <Model ModelUri="http://test.org/UA/MixedRefs/"
                        PublicationDate="2026-08-12T00:00:00Z"
                        Version="1.0.0" />
                </Models>
                <Aliases>
                    <Alias Alias="HasSubtype">i=45</Alias>
                    <Alias Alias="HasTypeDefinition">i=40</Alias>
                    <Alias Alias="HasComponent">i=47</Alias>
                    <Alias Alias="HasCondition">i=9006</Alias>
                </Aliases>
                <UAReferenceType NodeId="i=33" BrowseName="HierarchicalReferences" IsAbstract="true">
                    <DisplayName>HierarchicalReferences</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAReferenceType NodeId="i=47" BrowseName="HasComponent">
                    <DisplayName>HasComponent</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAReferenceType NodeId="i=32" BrowseName="NonHierarchicalReferences" IsAbstract="true">
                    <DisplayName>NonHierarchicalReferences</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=32</Reference>
                    </References>
                </UAReferenceType>
                <UAReferenceType NodeId="i=9006" BrowseName="HasCondition">
                    <DisplayName>HasCondition</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=32</Reference>
                    </References>
                </UAReferenceType>
                <UAObjectType NodeId="i=58" BrowseName="BaseObjectType">
                    <DisplayName>BaseObjectType</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                    </References>
                </UAObjectType>
                <UAObjectType NodeId="ns=1;s=ParentType" BrowseName="1:ParentType">
                    <DisplayName>ParentType</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                        <Reference ReferenceType="HasCondition">ns=1;s=Child</Reference>
                    </References>
                </UAObjectType>
                <UAObject NodeId="ns=1;s=Child" BrowseName="1:Child"
                    ParentNodeId="ns=1;s=ParentType">
                    <DisplayName>Child</DisplayName>
                    <References>
                        <Reference ReferenceType="HasTypeDefinition">i=58</Reference>
                        <Reference ReferenceType="HasComponent" IsForward="false">ns=1;s=ParentType</Reference>
                    </References>
                </UAObject>
            </UANodeSet>
            """;

        private const string NoReferencesNodeSet = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                <NamespaceUris>
                    <Uri>http://test.org/UA/NoRefs/</Uri>
                </NamespaceUris>
                <Models>
                    <Model ModelUri="http://test.org/UA/NoRefs/"
                        PublicationDate="2026-08-12T00:00:00Z"
                        Version="1.0.0" />
                </Models>
                <Aliases>
                    <Alias Alias="HasSubtype">i=45</Alias>
                    <Alias Alias="HasTypeDefinition">i=40</Alias>
                </Aliases>
                <UAReferenceType NodeId="i=33" BrowseName="HierarchicalReferences" IsAbstract="true">
                    <DisplayName>HierarchicalReferences</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAObjectType NodeId="i=58" BrowseName="BaseObjectType">
                    <DisplayName>BaseObjectType</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                    </References>
                </UAObjectType>
                <UAObject NodeId="ns=1;s=Orphan" BrowseName="1:Orphan">
                    <DisplayName>Orphan</DisplayName>
                </UAObject>
            </UANodeSet>
            """;

        private const string NoParentNodeSet = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                <NamespaceUris>
                    <Uri>http://test.org/UA/NoParent/</Uri>
                </NamespaceUris>
                <Models>
                    <Model ModelUri="http://test.org/UA/NoParent/"
                        PublicationDate="2026-08-12T00:00:00Z"
                        Version="1.0.0" />
                </Models>
                <Aliases>
                    <Alias Alias="HasSubtype">i=45</Alias>
                    <Alias Alias="HasTypeDefinition">i=40</Alias>
                </Aliases>
                <UAReferenceType NodeId="i=33" BrowseName="HierarchicalReferences" IsAbstract="true">
                    <DisplayName>HierarchicalReferences</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAObjectType NodeId="i=58" BrowseName="BaseObjectType">
                    <DisplayName>BaseObjectType</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                    </References>
                </UAObjectType>
                <UAObject NodeId="ns=1;s=Orphan" BrowseName="1:Orphan">
                    <DisplayName>Orphan</DisplayName>
                    <References>
                        <Reference ReferenceType="HasTypeDefinition">i=58</Reference>
                    </References>
                </UAObject>
            </UANodeSet>
            """;

        private const string ZeroAccessRestrictionsNodeSet = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                <NamespaceUris>
                    <Uri>http://test.org/UA/Restrictions/</Uri>
                </NamespaceUris>
                <Models>
                    <Model ModelUri="http://test.org/UA/Restrictions/"
                        PublicationDate="2026-08-12T00:00:00Z"
                        Version="1.0.0" />
                </Models>
                <Aliases>
                    <Alias Alias="HasSubtype">i=45</Alias>
                    <Alias Alias="HasTypeDefinition">i=40</Alias>
                </Aliases>
                <UAReferenceType NodeId="i=33" BrowseName="HierarchicalReferences" IsAbstract="true">
                    <DisplayName>HierarchicalReferences</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=33</Reference>
                    </References>
                </UAReferenceType>
                <UAObjectType NodeId="i=58" BrowseName="BaseObjectType">
                    <DisplayName>BaseObjectType</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                    </References>
                </UAObjectType>
                <UAObjectType NodeId="ns=1;s=Unrestricted"
                    BrowseName="1:Unrestricted"
                    AccessRestrictions="0">
                    <DisplayName>Unrestricted</DisplayName>
                    <References>
                        <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                    </References>
                </UAObjectType>
            </UANodeSet>
            """;

        private static ITelemetryContext CreateTelemetry()
        {
            return NUnitTelemetryContext.Create(logLevel: LogLevel.Error);
        }

        private static string ResourcePath(string fileName)
        {
            return Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", fileName);
        }
    }
}
