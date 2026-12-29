// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) that walk the address space and the type
    /// system: CUs "Base Info Core Structure", "Base Info Type System",
    /// "Base Info Type Information", "Base Info Placeholder Modelling Rules",
    /// "Address Space Complex Data Dictionary" and "Address Space Base" 003/004.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("BaseInfoCoreStructure")]
    public class BaseInfoCoreStructureComplianceTests : BaseInfoComplianceTestBase
    {
        private static readonly string[] s_keyValueFields = ["Key", "Value"];

        private List<ReferenceDescription>? m_instances;
        private Dictionary<NodeId, NodeId>? m_modellingRules;
        private readonly HashSet<NodeId> m_multipleRules = [];
        private Dictionary<NodeId, NodeId>? m_supertypes;

        // ----------------------------------------------------------------
        // Base Info Core Structure
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Core Structure | 000")]
        public async Task OpcUaNamespaceUsesLatestNodeSetAsync()
        {
            ModelDependencyAttribute? builtIn = AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(a => a.GetCustomAttributes<ModelDependencyAttribute>())
                .FirstOrDefault(m => m.ModelUri == Namespaces.OpcUa && m.Version != null);
            Assert.That(builtIn, Is.Not.Null, "The stack must carry the version of its OPC UA NodeSet.");

            NodeId metadata = await FindNamespaceMetadataAsync(Namespaces.OpcUa).ConfigureAwait(false);
            Assert.That(metadata.IsNull, Is.False, "Server.Namespaces must describe the OPC UA namespace.");

            DataValue version = await ReadAsync(
                await FindChildAsync(metadata, BrowseNames.NamespaceVersion).ConfigureAwait(false)).ConfigureAwait(false);
            DataValue publication = await ReadAsync(
                await FindChildAsync(metadata, BrowseNames.NamespacePublicationDate).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(version.WrappedValue.GetString(), Is.EqualTo(builtIn!.Version),
                "NamespaceVersion must be the version of the NodeSet the stack is built from.");
            Assert.That(version.WrappedValue.GetString(), Does.StartWith("1.05."),
                "The server supports specification version 1.05.");
            Assert.That(publication.WrappedValue.TryGetValue(out DateTimeUtc published), Is.True);
            Assert.That(((DateTime)published).Date,
                Is.EqualTo(DateTime.Parse(builtIn.PublicationDate!, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal).Date));
        }

        [Test]
        [Property("Compliance", "Base Info Core Structure | 001")]
        public async Task ServerObjectCompliesWithServerTypeAsync()
        {
            DataValue typeDefinition = await ReadAsync(ObjectIds.Server, Attributes.BrowseName).ConfigureAwait(false);
            Assert.That(typeDefinition.WrappedValue.GetQualifiedName().Name, Is.EqualTo(BrowseNames.Server));
            List<ReferenceDescription> serverType = await BrowseAllAsync(
                ObjectIds.Server, referenceTypeId: ReferenceTypeIds.HasTypeDefinition).ConfigureAwait(false);
            Assert.That(serverType.Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris)),
                Is.EquivalentTo(new[] { ObjectTypeIds.ServerType }));

            // Every Mandatory InstanceDeclaration of ServerType (recursively) must
            // be present on the Server object with the same NodeClass.
            var paths = new List<(List<QualifiedName> Path, NodeClass NodeClass)>();
            await CollectMandatoryPathsAsync(ObjectTypeIds.ServerType, [], paths).ConfigureAwait(false);
            Assert.That(paths, Is.Not.Empty);

            BrowsePath[] browsePaths = paths.Select(p => new BrowsePath
            {
                StartingNode = ObjectIds.Server,
                RelativePath = new RelativePath
                {
                    Elements = p.Path.Select(n => new RelativePathElement
                    {
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        TargetName = n
                    }).ToArray().ToArrayOf()
                }
            }).ToArray();
            // ServerDiagnostics content is only visible to an administrator.
            Client.ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
            try
            {
                TranslateBrowsePathsToNodeIdsResponse translated = await admin.TranslateBrowsePathsToNodeIdsAsync(
                    null, browsePaths.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);

                var missing = new List<string>();
                var targets = new List<NodeId>();
                for (int i = 0; i < paths.Count; i++)
                {
                    BrowsePathResult result = translated.Results[i];
                    string name = string.Join("/", paths[i].Path.Select(q => q.Name));
                    if (StatusCode.IsBad(result.StatusCode) || result.Targets.Count == 0)
                    {
                        missing.Add(name);
                        targets.Add(NodeId.Null);
                        continue;
                    }
                    targets.Add(ExpandedNodeId.ToNodeId(result.Targets[0].TargetId, admin.NamespaceUris));
                }
                Assert.That(missing, Is.Empty, "Mandatory components of ServerType missing on the Server object.");

                for (int i = 0; i < paths.Count; i++)
                {
                    DataValue nodeClass = await ReadAsync(targets[i], Attributes.NodeClass, admin).ConfigureAwait(false);
                    Assert.That((NodeClass)nodeClass.WrappedValue.GetInt32(), Is.EqualTo(paths[i].NodeClass),
                        string.Join("/", paths[i].Path.Select(q => q.Name)));
                }
            }
            finally
            {
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Core Structure | 002")]
        public async Task ObjectsTypesAndViewsHaveBrowseNamesAsync()
        {
            var expected = new Dictionary<NodeId, string>
            {
                [ObjectIds.ObjectsFolder] = "Objects",
                [ObjectIds.TypesFolder] = "Types",
                [ObjectIds.ViewsFolder] = "Views"
            };
            foreach (KeyValuePair<NodeId, string> entry in expected)
            {
                DataValue browseName = await ReadAsync(entry.Key, Attributes.BrowseName).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(browseName.StatusCode), Is.True, $"{entry.Key}");
                Assert.That(browseName.WrappedValue.GetQualifiedName(), Is.EqualTo(new QualifiedName(entry.Value)));
            }
        }

        [Test]
        [Property("Compliance", "Base Info Core Structure | 003")]
        public async Task RootReferencesAreCompliantAsync()
        {
            List<ReferenceDescription> references = await BrowseAllAsync(
                ObjectIds.RootFolder, BrowseDirection.Both, NodeId.Null).ConfigureAwait(false);
            Assert.That(references, Is.Not.Empty);

            NodeId[] organized = references
                .Where(r => r.IsForward && r.ReferenceTypeId == ReferenceTypeIds.Organizes)
                .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris))
                .ToArray();
            Assert.That(organized, Does.Contain(ObjectIds.ObjectsFolder)
                .And.Contain(ObjectIds.TypesFolder)
                .And.Contain(ObjectIds.ViewsFolder));
            Assert.That(references.Any(r => r.IsForward &&

                r.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition &&
                ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris) == ObjectTypeIds.FolderType),
                Is.True, "Root is a FolderType object.");
            Assert.That(references.Where(r => r.IsForward && r.NodeClass == NodeClass.Variable), Is.Empty,
                "No Variables are present under Root.");
            Assert.That(references.Where(r => !r.IsForward && r.ReferenceTypeId != ReferenceTypeIds.HasTypeDefinition),
                Is.Empty, "Root is the top of the hierarchy.");
        }

        [Test]
        [Property("Compliance", "Base Info Core Structure | 004")]
        public async Task LocalTimeMatchesTimeZoneOfServerAsync()
        {
            // The server runs in-process, so its time zone is the local time zone
            // of the test machine (changing the machine time zone is not feasible).
            TimeZoneDataType localTime = await ReadLocalTimeAsync().ConfigureAwait(false);
            DataValue currentTime = await ReadAsync(VariableIds.Server_ServerStatus_CurrentTime).ConfigureAwait(false);
            DateTime utc = (DateTime)currentTime.WrappedValue.GetDateTime();

            TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(utc);
            Assert.That(localTime.Offset, Is.EqualTo((short)offset.TotalMinutes),
                "LocalTime.Offset must be the offset of the server's time zone at CurrentTime.");
            Assert.That(localTime.DaylightSavingInOffset, Is.EqualTo(TimeZoneInfo.Local.IsDaylightSavingTime(utc)));

            DateTime local = utc.AddMinutes(localTime.Offset);
            DateTime expected = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local);
            Assert.That(local, Is.EqualTo(expected).Within(TimeSpan.FromSeconds(1)));
        }

        [Test]
        public void LocalTimeIsSampledForMonitoredItems()
        {
            // No one reports a daylight saving change, so subscribers only see it when
            // the server samples the property.
            PropertyState<TimeZoneDataType>? localTime = ReferenceServer.CurrentInstance.ServerObject.LocalTime;
            Assert.That(localTime, Is.Not.Null);
            Assert.That(localTime!.ValueSource.ReportsChanges, Is.False);
        }

        [Test]
        public async Task DecimalVariableAcceptsItsOwnValueAsync()
        {
            NodeId node = ToNodeId(new ExpandedNodeId("Scalar_Static_Decimal", Quickstarts.ReferenceServer.Namespaces.ReferenceServer));
            DataValue before = await ReadAsync(node).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(before.StatusCode), Is.True, $"Read: {before.StatusCode}");

            WriteResponse response = await Session.WriteAsync(null,
                new WriteValue[]
                {
                    new()
                    {
                        NodeId = node,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(before.WrappedValue)
                    }
                }.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));

            DataValue after = await ReadAsync(node).ConfigureAwait(false);
            Assert.That(after.WrappedValue, Is.EqualTo(before.WrappedValue));
        }

        [Test]
        [Property("Compliance", "Base Info Core Structure | 005")]
        public async Task ServerHasNamespacesObjectAsync()
        {
            NodeId namespaces = await FindChildAsync(ObjectIds.Server, BrowseNames.Namespaces).ConfigureAwait(false);
            Assert.That(namespaces, Is.EqualTo(ObjectIds.Server_Namespaces));
            List<ReferenceDescription> typeDefinition = await BrowseAllAsync(
                namespaces, referenceTypeId: ReferenceTypeIds.HasTypeDefinition).ConfigureAwait(false);
            Assert.That(typeDefinition.Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris)),
                Is.EquivalentTo(new[] { ObjectTypeIds.NamespacesType }));
        }

        [Test]
        [Property("Compliance", "Base Info Core Structure | 006")]
        public async Task NamespacesObjectDescribesNamespaceArrayAsync()
        {
            DataValue namespaceArray = await ReadAsync(VariableIds.Server_NamespaceArray).ConfigureAwait(false);
            Assert.That(namespaceArray.WrappedValue.TryGetValue(out ArrayOf<string> uris), Is.True);

            List<ReferenceDescription> entries = await BrowseAllAsync(ObjectIds.Server_Namespaces).ConfigureAwait(false);
            var metadataObjects = entries.Where(r => r.NodeClass == NodeClass.Object).ToList();
            Assert.That(metadataObjects, Is.Not.Empty);

            string[] mandatory =
            [
                BrowseNames.NamespaceUri,
                BrowseNames.NamespaceVersion,
                BrowseNames.NamespacePublicationDate,
                BrowseNames.IsNamespaceSubset,
                BrowseNames.StaticNodeIdTypes,
                BrowseNames.StaticNumericNodeIdRange,
                BrowseNames.StaticStringNodeIdPattern
            ];
            var described = new HashSet<string>();
            foreach (ReferenceDescription entry in metadataObjects)
            {
                NodeId entryId = ExpandedNodeId.ToNodeId(entry.NodeId, Session.NamespaceUris);
                List<ReferenceDescription> properties = await BrowseAllAsync(entryId).ConfigureAwait(false);
                foreach (string name in mandatory)
                {
                    Assert.That(properties.Any(p => p.BrowseName.Name == name), Is.True,
                        $"{entry.BrowseName} must have the {name} property.");
                }
                NodeId uriNode = ExpandedNodeId.ToNodeId(
                    properties.First(p => p.BrowseName.Name == BrowseNames.NamespaceUri).NodeId, Session.NamespaceUris);
                string uri = (await ReadAsync(uriNode).ConfigureAwait(false)).WrappedValue.GetString();
                Assert.That(uris.ToArray()!, Does.Contain(uri), $"{uri} must be in the NamespaceArray.");
                described.Add(uri);
            }
            Assert.That(described, Does.Contain(Namespaces.OpcUa));
        }

        [Test]
        [Property("Compliance", "Base Info Core Structure | 007")]
        public async Task LocalTimePropertyIsValidAsync()
        {
            NodeId localTime = await FindChildAsync(ObjectIds.Server, BrowseNames.LocalTime).ConfigureAwait(false);
            Assert.That(localTime, Is.EqualTo(VariableIds.Server_LocalTime), "The optional LocalTime property exists.");
            DataValue dataType = await ReadAsync(localTime, Attributes.DataType).ConfigureAwait(false);
            Assert.That(dataType.WrappedValue.GetNodeId(), Is.EqualTo(DataTypeIds.TimeZoneDataType));

            TimeZoneDataType value = await ReadLocalTimeAsync().ConfigureAwait(false);
            Assert.That(value.Offset, Is.InRange((short)(-14 * 60), (short)(14 * 60)),
                "The offset is a valid time zone offset in minutes.");
        }

        // ----------------------------------------------------------------
        // Base Info Type System
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Type System | 001")]
        public async Task RootContainsTypeSystemFoldersAsync()
        {
            List<ReferenceDescription> root = await BrowseAllAsync(ObjectIds.RootFolder).ConfigureAwait(false);
            Assert.That(root.Select(r => r.BrowseName.Name),
                Does.Contain("Objects").And.Contain("Types").And.Contain("Views"));

            List<ReferenceDescription> types = await BrowseAllAsync(ObjectIds.TypesFolder).ConfigureAwait(false);
            NodeId[] typeFolders = types.Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris)).ToArray();
            Assert.That(typeFolders, Does.Contain(ObjectIds.ObjectTypesFolder)
                .And.Contain(ObjectIds.VariableTypesFolder)
                .And.Contain(ObjectIds.DataTypesFolder)
                .And.Contain(ObjectIds.ReferenceTypesFolder));

            var roots = new Dictionary<NodeId, NodeId>
            {
                [ObjectIds.ObjectTypesFolder] = ObjectTypeIds.BaseObjectType,
                [ObjectIds.VariableTypesFolder] = VariableTypeIds.BaseVariableType,
                [ObjectIds.DataTypesFolder] = DataTypeIds.BaseDataType,
                [ObjectIds.ReferenceTypesFolder] = ReferenceTypeIds.References
            };
            foreach (KeyValuePair<NodeId, NodeId> folder in roots)
            {
                List<ReferenceDescription> children = await BrowseAllAsync(folder.Key).ConfigureAwait(false);
                Assert.That(children.Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris)),
                    Does.Contain(folder.Value), $"{folder.Key} must organize {folder.Value}.");
            }
        }

        [Test]
        [Property("Compliance", "Base Info Type System | 002")]
        public async Task TypeSystemContainsAllStandardTypesAsync()
        {
            // The dictionary of the OPC UA defined types is the NodeSet the stack
            // is built from (src/Opc.Ua.Core/Schema/Opc.Ua.NodeSet.xml).
            string? nodeSetPath = FindRepositoryFile(Path.Combine("src", "Opc.Ua.Core", "Schema", "Opc.Ua.NodeSet.xml"));
            if (nodeSetPath == null)
            {
                Assert.Ignore("The OPC UA NodeSet of the stack is not available next to the test binaries.");
            }
            var classes = new Dictionary<string, NodeClass>
            {
                ["UAObjectType"] = NodeClass.ObjectType,
                ["UAVariableType"] = NodeClass.VariableType,
                ["UADataType"] = NodeClass.DataType,
                ["UAReferenceType"] = NodeClass.ReferenceType
            };
            var expected = XDocument.Load(nodeSetPath!).Root!.Elements()
                .Where(e => classes.ContainsKey(e.Name.LocalName))
                .Select(e => (Id: NodeId.Parse((string)e.Attribute("NodeId")!),
                    Name: (string)e.Attribute("BrowseName")!,
                    NodeClass: classes[e.Name.LocalName]))
                .ToList();
            Assert.That(expected, Has.Count.GreaterThan(500));

            var problems = new List<string>();
            for (int offset = 0; offset < expected.Count; offset += 400)
            {
                var batch = expected.Skip(offset).Take(400).ToList();
                var reads = new List<ReadValueId>();
                foreach ((NodeId id, string _, NodeClass _) in batch)
                {
                    reads.Add(new ReadValueId { NodeId = id, AttributeId = Attributes.NodeClass });
                    reads.Add(new ReadValueId { NodeId = id, AttributeId = Attributes.BrowseName });
                }
                ReadResponse response = await Session.ReadAsync(
                    null, 0, TimestampsToReturn.Neither, reads.ToArray().ToArrayOf(), CancellationToken.None)
                    .ConfigureAwait(false);
                for (int i = 0; i < batch.Count; i++)
                {
                    DataValue nodeClass = response.Results[2 * i];
                    DataValue browseName = response.Results[(2 * i) + 1];
                    if (StatusCode.IsBad(nodeClass.StatusCode))
                    {
                        problems.Add($"{batch[i].Name} ({batch[i].Id}) missing: {nodeClass.StatusCode}");
                        continue;
                    }
                    if ((NodeClass)nodeClass.WrappedValue.GetInt32() != batch[i].NodeClass)
                    {
                        problems.Add($"{batch[i].Name} has NodeClass {(NodeClass)nodeClass.WrappedValue.GetInt32()}");
                    }
                    QualifiedName qn = browseName.WrappedValue.GetQualifiedName();
                    if (qn.NamespaceIndex != 0 || qn.Name != batch[i].Name)
                    {
                        problems.Add($"{batch[i].Id} has BrowseName {qn} instead of {batch[i].Name}");
                    }
                }
            }

            // and the server has no OPC UA type the specification does not define
            Dictionary<NodeId, NodeId> supertypes = await GetSupertypesAsync().ConfigureAwait(false);
            var known = new HashSet<NodeId>(expected.Select(e => e.Id));
            foreach (NodeId type in supertypes.Keys.Where(t => t.NamespaceIndex == 0 && !known.Contains(t)))
            {
                problems.Add($"{type} is not an OPC UA defined type.");
            }
            foreach (string problem in problems)
            {
                TestContext.Out.WriteLine(problem);
            }
            Assert.That(problems, Is.Empty);
        }

        private static string? FindRepositoryFile(string relativePath)
        {
            for (DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory);
                directory != null;
                directory = directory.Parent)
            {
                string candidate = Path.Combine(directory.FullName, relativePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            return null;
        }


        [TestCase(DataTypes.Structure, DataTypes.StructureField)]
        [TestCase(DataTypes.Structure, DataTypes.DataTypeDefinition)]
        [Property("Compliance", "Base Info Type System | 003")]
        public async Task StructureHasStructureFieldAndDataTypeDefinitionAsync(uint supertype, uint subtype)
        {
            await AssertSubtypeAsync(new NodeId(supertype), new NodeId(subtype)).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Type System | 005")]
        public async Task NumberHasDecimalAsync()
        {
            await AssertSubtypeAsync(DataTypeIds.Number, DataTypeIds.Decimal).ConfigureAwait(false);
        }

        [TestCase(DataTypes.StructureDefinition)]
        [TestCase(DataTypes.EnumDefinition)]
        [Property("Compliance", "Base Info Type System | 006")]
        public async Task DataTypeDefinitionHasStructureAndEnumDefinitionAsync(uint subtype)
        {
            await AssertSubtypeAsync(DataTypeIds.DataTypeDefinition, new NodeId(subtype)).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Type System | 007")]
        public async Task EnumValueTypeHasEnumFieldAsync()
        {
            await AssertSubtypeAsync(DataTypeIds.EnumValueType, DataTypeIds.EnumField).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Type System | 008")]
        public async Task StructureHasKeyValuePairAsync()
        {
            await AssertSubtypeAsync(DataTypeIds.Structure, DataTypeIds.KeyValuePair).ConfigureAwait(false);
            DataValue definition = await ReadAsync(DataTypeIds.KeyValuePair, Attributes.DataTypeDefinition)
                .ConfigureAwait(false);
            Assert.That(definition.WrappedValue.TryGetValue(out ExtensionObject extension), Is.True);
            Assert.That(extension.TryGetValue(out StructureDefinition? structure), Is.True);
            Assert.That(structure!.Fields.ToArray()!.Select(f => f.Name), Is.EqualTo(s_keyValueFields));
        }

        [Test]
        [Property("Compliance", "Base Info Type System | 009")]
        public async Task KeyValuePairInstancesHaveValuesAsync()
        {
            List<ReferenceDescription> instances = await GetInstancesAsync().ConfigureAwait(false);
            var variables = instances.Where(r => r.NodeClass == NodeClass.Variable)
                .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris))
                .ToList();
            List<NodeId> dataTypes = await ReadDataTypesAsync(variables).ConfigureAwait(false);
            var keyValuePairs = variables.Where((_, i) => dataTypes[i] == DataTypeIds.KeyValuePair).ToList();
            Assert.That(keyValuePairs, Is.Not.Empty, "The reference server has KeyValuePair variables.");

            ArrayOf<DataValue> values = await ReadValuesAsync(keyValuePairs).ConfigureAwait(false);
            for (int i = 0; i < keyValuePairs.Count; i++)
            {
                DataValue value = values[i];
                if (StatusCode.IsBad(value.StatusCode))
                {
                    Assert.That(value.StatusCode.Code,
                        Is.EqualTo(StatusCodes.BadNotReadable).Or.EqualTo(StatusCodes.BadUserAccessDenied),
                        $"{keyValuePairs[i]}");
                    continue;
                }
                if (value.WrappedValue.IsNull)
                {
                    continue;
                }
                var pairs = new List<KeyValuePair>();
                if (value.WrappedValue.TryGetValue(out ExtensionObject single) &&
                    single.TryGetValue(out KeyValuePair? pair))
                {
                    pairs.Add(pair!);
                }
                else
                {
                    Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> array), Is.True,
                        $"{keyValuePairs[i]} must hold KeyValuePair values.");
                    foreach (ExtensionObject element in array)
                    {
                        Assert.That(element.TryGetValue(out KeyValuePair? item), Is.True, $"{keyValuePairs[i]}");
                        pairs.Add(item!);
                    }
                }
                foreach (KeyValuePair item in pairs)
                {
                    Assert.That(item.Key.IsNull, Is.False, $"{keyValuePairs[i]}: the Key is mandatory.");
                }
            }
        }

        [Test]
        [Property("Compliance", "Base Info Type System | 010")]
        public async Task FiniteStateMachineTypeHasAvailableStatesAndTransitionsAsync()
        {
            await AssertSubtypeAsync(ObjectTypeIds.StateMachineType, ObjectTypeIds.FiniteStateMachineType)
                .ConfigureAwait(false);
            List<ReferenceDescription> children = await BrowseAllAsync(
                ObjectTypeIds.FiniteStateMachineType, referenceTypeId: ReferenceTypeIds.Aggregates).ConfigureAwait(false);
            foreach (string name in new[] { BrowseNames.AvailableStates, BrowseNames.AvailableTransitions })
            {
                ReferenceDescription? property = children.FirstOrDefault(r => r.BrowseName.Name == name);
                Assert.That(property, Is.Not.Null, $"FiniteStateMachineType must define {name}.");
                NodeId propertyId = ExpandedNodeId.ToNodeId(property!.NodeId, Session.NamespaceUris);
                Assert.That((await ReadAsync(propertyId, Attributes.DataType).ConfigureAwait(false))
                    .WrappedValue.GetNodeId(), Is.EqualTo(DataTypeIds.NodeId));
                Assert.That((await ReadAsync(propertyId, Attributes.ValueRank).ConfigureAwait(false))
                    .WrappedValue.GetInt32(), Is.EqualTo(ValueRanks.OneDimension));
            }
        }

        // ----------------------------------------------------------------
        // Base Info Type Information
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Type Information | 001")]
        public async Task InstanceDeclarationBrowsePathsAreUniqueAsync()
        {
            Dictionary<NodeId, NodeId> supertypes = await GetSupertypesAsync().ConfigureAwait(false);
            var objectTypes = supertypes.Keys.Where(t => IsSubtypeOf(t, ObjectTypeIds.BaseObjectType, supertypes))
                .Concat([ObjectTypeIds.BaseObjectType])
                .ToList();
            Assert.That(objectTypes, Has.Count.GreaterThan(100));

            var duplicates = new List<string>();
            var visited = new HashSet<NodeId>(objectTypes);
            List<NodeId> frontier = objectTypes;
            while (frontier.Count > 0)
            {
                Dictionary<NodeId, List<ReferenceDescription>> children = await BrowseManyAsync(
                    frontier.Select(n => new BrowseDescription
                    {
                        NodeId = n,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.Aggregates,
                        IncludeSubtypes = true,
                        NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable | NodeClass.Method),
                        ResultMask = (uint)BrowseResultMask.All
                    }).ToList()).ConfigureAwait(false);

                var next = new List<NodeId>();
                foreach (KeyValuePair<NodeId, List<ReferenceDescription>> entry in children)
                {
                    foreach (IGrouping<QualifiedName, ReferenceDescription> group in entry.Value
                        .GroupBy(r => r.BrowseName)
                        .Where(g => g.Select(r => r.NodeId).Distinct().Count() > 1))
                    {
                        duplicates.Add($"{entry.Key}/{group.Key}");
                    }
                    foreach (ReferenceDescription child in entry.Value)
                    {
                        NodeId childId = ExpandedNodeId.ToNodeId(child.NodeId, Session.NamespaceUris);
                        if (!childId.IsNull && visited.Add(childId))
                        {
                            next.Add(childId);
                        }
                    }
                }
                frontier = next;
            }
            Assert.That(duplicates, Is.Empty, "Two InstanceDeclarations share a BrowsePath.");
        }

        // ----------------------------------------------------------------
        // Base Info Placeholder Modelling Rules
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Placeholder Modelling Rules | 001")]
        public async Task PlaceholderInstanceDeclarationsAreCompliantAsync()
        {
            List<NodeId> placeholders = await GetPlaceholderDeclarationsAsync(ObjectIds.ModellingRule_OptionalPlaceholder)
                .ConfigureAwait(false);
            placeholders.AddRange(await GetPlaceholderDeclarationsAsync(ObjectIds.ModellingRule_MandatoryPlaceholder)
                .ConfigureAwait(false));
            Assert.That(placeholders, Is.Not.Empty, "The type system uses placeholder modelling rules.");

            // Step 1: a placeholder has no other ModellingRule (no further constraint).
            Assert.That(placeholders.Where(m_multipleRules.Contains), Is.Empty,
                "A placeholder must have exactly one ModellingRule.");

            // Step 2: BrowseName and DisplayName are enclosed in angle brackets.
            var reads = placeholders.SelectMany(p => new[]
            {
                new ReadValueId { NodeId = p, AttributeId = Attributes.BrowseName },
                new ReadValueId { NodeId = p, AttributeId = Attributes.DisplayName }
            }).ToList();
            var notEnclosed = new List<string>();
            for (int offset = 0; offset < reads.Count; offset += 1000)
            {
                var batch = reads.Skip(offset).Take(1000).ToList();
                ReadResponse response = await Session.ReadAsync(
                    null, 0, TimestampsToReturn.Neither, batch.ToArray().ToArrayOf(), CancellationToken.None)
                    .ConfigureAwait(false);
                for (int i = 0; i < batch.Count; i++)
                {
                    string? name = batch[i].AttributeId == Attributes.BrowseName
                        ? response.Results[i].WrappedValue.GetQualifiedName().Name
                        : response.Results[i].WrappedValue.GetLocalizedText().Text;
                    if (name == null || name.Length < 2 || name[0] != '<' || name[name.Length - 1] != '>')
                    {
                        notEnclosed.Add($"{batch[i].NodeId} {name}");
                    }
                }
            }
            // The CTT only logs a warning for names that are not enclosed.
            foreach (string entry in notEnclosed)
            {
                TestContext.Out.WriteLine($"Warning: placeholder name not enclosed in <>: {entry}");
            }
            Assert.That(notEnclosed, Has.Count.LessThan(reads.Count), "Placeholder names use the <Name> convention.");
        }

        // ----------------------------------------------------------------
        // Address Space Complex Data Dictionary
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Address Space Complex Data Dictionary | 001")]
        public async Task StructureSubtypesAreConformantAsync()
        {
            List<(NodeId Id, NodeId Supertype, StructureDefinition? Definition, bool IsAbstract)> structures =
                await GetStructuresAsync().ConfigureAwait(false);
            Assert.That(structures, Has.Count.GreaterThan(50));

            var problems = new List<string>();
            foreach ((NodeId id, NodeId supertype, StructureDefinition? definition, bool isAbstract) in structures)
            {
                if (definition == null)
                {
                    problems.Add($"{id} has no StructureDefinition.");
                    continue;
                }
                if (definition.BaseDataType != supertype)
                {
                    problems.Add($"{id} BaseDataType {definition.BaseDataType} is not its supertype {supertype}.");
                }
                if (isAbstract != definition.DefaultEncodingId.IsNull)
                {
                    problems.Add($"{id} DefaultEncodingId {definition.DefaultEncodingId} does not match IsAbstract={isAbstract}.");
                }
                if (definition.Fields.ToArray()!.Any(f => string.IsNullOrEmpty(f.Name)))
                {
                    problems.Add($"{id} has a field without a name.");
                }
            }
            Assert.That(problems, Is.Empty);
        }

        [Test]
        [Property("Compliance", "Address Space Complex Data Dictionary | 002")]
        public async Task DataTypeDictionariesAreValidAsync()
        {
            List<ReferenceDescription> dictionaries = await BrowseAllAsync(
                ObjectIds.OPCBinarySchema_TypeSystem, referenceTypeId: ReferenceTypeIds.HasComponent).ConfigureAwait(false);
            dictionaries = dictionaries.Where(d => d.NodeClass == NodeClass.Variable).ToList();
            if (dictionaries.Count == 0)
            {
                Assert.Ignore("The server exposes no OPC Binary DataTypeDictionary.");
            }

            var problems = new List<string>();
            foreach (ReferenceDescription dictionary in dictionaries)
            {
                NodeId dictionaryId = ExpandedNodeId.ToNodeId(dictionary.NodeId, Session.NamespaceUris);
                DataValue value = await ReadAsync(dictionaryId).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, $"{dictionary.BrowseName}: {value.StatusCode}");
                byte[] schema = value.WrappedValue.GetByteString().ToArray();
                Assert.That(schema, Is.Not.Null.And.Not.Empty, $"{dictionary.BrowseName} must hold the schema.");

                XElement root;
                using (var stream = new MemoryStream(schema))
                {
                    root = XDocument.Load(stream).Root!;
                }
                Assert.That(root.Name.LocalName, Is.EqualTo("TypeDictionary"), $"{dictionary.BrowseName}");
                var typeNames = new HashSet<string>(root.Elements()
                    .Where(e => e.Name.LocalName is "StructuredType" or "EnumeratedType" or "OpaqueType")
                    .Select(e => (string)e.Attribute("Name")!));

                // the NamespaceUri property is the TargetNamespace of the schema
                NodeId namespaceUri = await FindChildAsync(dictionaryId, BrowseNames.NamespaceUri).ConfigureAwait(false);
                if (!namespaceUri.IsNull)
                {
                    string uri = (await ReadAsync(namespaceUri).ConfigureAwait(false)).WrappedValue.GetString();
                    if (uri != (string?)root.Attribute("TargetNamespace"))
                    {
                        problems.Add($"{dictionary.BrowseName}: NamespaceUri {uri} differs from the TargetNamespace.");
                    }
                }

                // every DataTypeDescription names a type of the schema
                List<ReferenceDescription> descriptions = await BrowseAllAsync(
                    dictionaryId, referenceTypeId: ReferenceTypeIds.HasComponent).ConfigureAwait(false);
                var descriptionIds = descriptions.Where(d => d.NodeClass == NodeClass.Variable)
                    .Select(d => ExpandedNodeId.ToNodeId(d.NodeId, Session.NamespaceUris)).ToList();
                ArrayOf<DataValue> names = await ReadValuesAsync(descriptionIds).ConfigureAwait(false);
                for (int i = 0; i < descriptionIds.Count; i++)
                {
                    string? name = names[i].WrappedValue.GetString();
                    if (name == null || !typeNames.Contains(name))
                    {
                        problems.Add($"{dictionary.BrowseName}: description {descriptionIds[i]} '{name}' is not in the schema.");
                    }
                }
            }
            Assert.That(problems, Is.Empty);
        }

        [Test]
        [Property("Compliance", "Address Space Complex Data Dictionary | 003")]
        public async Task StructureFieldDataTypesAreValidAsync()
        {
            List<(NodeId Id, NodeId Supertype, StructureDefinition? Definition, bool IsAbstract)> structures =
                await GetStructuresAsync().ConfigureAwait(false);
            var fieldTypes = structures.Where(s => s.Definition != null)
                .SelectMany(s => s.Definition!.Fields.ToArray()!.Select(f => f.DataType))
                .Distinct()
                .ToList();

            var reads = fieldTypes.SelectMany(t => new[]
            {
                new ReadValueId { NodeId = t, AttributeId = Attributes.NodeClass },
                new ReadValueId { NodeId = t, AttributeId = Attributes.IsAbstract }
            }).ToList();
            var problems = new List<string>();
            int abstractCount = 0;
            for (int offset = 0; offset < reads.Count; offset += 1000)
            {
                var batch = reads.Skip(offset).Take(1000).ToList();
                ReadResponse response = await Session.ReadAsync(
                    null, 0, TimestampsToReturn.Neither, batch.ToArray().ToArrayOf(), CancellationToken.None)
                    .ConfigureAwait(false);
                for (int i = 0; i < batch.Count; i += 2)
                {
                    DataValue nodeClass = response.Results[i];
                    if (StatusCode.IsBad(nodeClass.StatusCode) ||
                        (NodeClass)nodeClass.WrappedValue.GetInt32() != NodeClass.DataType)
                    {
                        problems.Add($"Field DataType {batch[i].NodeId} is not a DataType node.");
                        continue;
                    }
                    if (response.Results[i + 1].WrappedValue.GetBoolean())
                    {
                        abstractCount++;
                    }
                }
            }
            TestContext.Out.WriteLine($"{abstractCount} abstract field DataTypes (encoded as Variant / ExtensionObject).");
            Assert.That(problems, Is.Empty);
            Assert.That(abstractCount, Is.GreaterThan(0), "Abstract field types such as BaseDataType or Number are used.");
        }

        [Test]
        [Property("Compliance", "Address Space Complex Data Dictionary | 004")]
        public async Task StructureSubtypesExtendSupertypeDefinitionAsync()
        {
            List<(NodeId Id, NodeId Supertype, StructureDefinition? Definition, bool IsAbstract)> structures =
                await GetStructuresAsync().ConfigureAwait(false);
            var byId = structures.Where(s => s.Definition != null).ToDictionary(s => s.Id, s => s.Definition!);

            var problems = new List<string>();
            int compared = 0;
            foreach (KeyValuePair<NodeId, StructureDefinition> entry in byId)
            {
                if (!byId.TryGetValue(entry.Value.BaseDataType, out StructureDefinition? parent))
                {
                    continue; // direct subtype of Structure / Union
                }
                compared++;
                StructureField[] fields = entry.Value.Fields.ToArray()!;
                StructureField[] parentFields = parent.Fields.ToArray()!;
                if (fields.Length < parentFields.Length)
                {
                    problems.Add($"{entry.Key} has fewer fields than its supertype.");
                    continue;
                }
                for (int i = 0; i < parentFields.Length; i++)
                {

                    if (fields[i].Name != parentFields[i].Name ||
                        fields[i].DataType != parentFields[i].DataType ||
                        fields[i].ValueRank != parentFields[i].ValueRank)
                    {
                        problems.Add($"{entry.Key} field {i} ({fields[i].Name}) differs from the supertype field {parentFields[i].Name}.");
                        break;
                    }
                }
            }
            Assert.That(compared, Is.GreaterThan(0));
            Assert.That(problems, Is.Empty);
        }

        // ----------------------------------------------------------------
        // Address Space Base
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Address Space Base | 003")]
        public async Task VariablesUseValidDataTypesAsync()
        {
            List<ReferenceDescription> instances = await GetInstancesAsync().ConfigureAwait(false);
            var variables = instances.Where(r => r.NodeClass == NodeClass.Variable)
                .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris))
                .ToList();
            Assert.That(variables, Has.Count.GreaterThan(100));

            List<NodeId> dataTypes = await ReadDataTypesAsync(variables).ConfigureAwait(false);

            // nodes with AccessRestrictions (signing / encryption required) are read
            // again by the administrator over an encrypted channel
            var restricted = variables.Where((_, i) => dataTypes[i].IsNull).ToList();
            if (restricted.Count > 0)
            {
                Client.ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
                try
                {
                    List<NodeId> adminDataTypes = await ReadDataTypesAsync(restricted, admin).ConfigureAwait(false);
                    for (int i = 0, r = 0; i < variables.Count; i++)
                    {
                        if (dataTypes[i].IsNull)
                        {
                            dataTypes[i] = adminDataTypes[r++];
                        }
                    }
                }
                finally
                {
                    await CloseAsync(admin).ConfigureAwait(false);
                }
            }
            var missingDataType = variables.Where((_, i) => dataTypes[i].IsNull).ToList();
            Assert.That(missingDataType, Is.Empty, "Every Variable must have a DataType.");

            List<NodeId> distinct = dataTypes.Distinct().ToList();
            var reads = distinct.Select(t => new ReadValueId { NodeId = t, AttributeId = Attributes.NodeClass }).ToList();
            ReadResponse response = await Session.ReadAsync(
                null, 0, TimestampsToReturn.Neither, reads.ToArray().ToArrayOf(), CancellationToken.None)
                .ConfigureAwait(false);
            var invalid = new List<string>();
            for (int i = 0; i < distinct.Count; i++)
            {
                DataValue nodeClass = response.Results[i];
                if (StatusCode.IsBad(nodeClass.StatusCode) ||
                    (NodeClass)nodeClass.WrappedValue.GetInt32() != NodeClass.DataType)
                {
                    NodeId dataType = distinct[i];
                    IEnumerable<NodeId> users = variables.Where((_, v) => dataTypes[v] == dataType).Take(5);
                    invalid.Add($"{dataType} ({nodeClass.StatusCode}) used by {string.Join(", ", users)}");
                }
            }
            Assert.That(invalid, Is.Empty, "The DataType attribute must reference a DataType node.");
        }

        [Test]
        [Property("Compliance", "Address Space Base | 004")]
        public async Task NoInstancesOfAbstractTypesAsync()
        {
            List<ReferenceDescription> instances = await GetInstancesAsync().ConfigureAwait(false);
            var typeDefinitions = instances
                .Where(r => (r.NodeClass == NodeClass.Object || r.NodeClass == NodeClass.Variable) && !r.TypeDefinition.IsNull)
                .GroupBy(r => ExpandedNodeId.ToNodeId(r.TypeDefinition, Session.NamespaceUris))
                .ToList();
            Assert.That(typeDefinitions, Is.Not.Empty);

            var reads = typeDefinitions
                .Select(g => new ReadValueId { NodeId = g.Key, AttributeId = Attributes.IsAbstract }).ToList();
            ReadResponse response = await Session.ReadAsync(
                null, 0, TimestampsToReturn.Neither, reads.ToArray().ToArrayOf(), CancellationToken.None)
                .ConfigureAwait(false);
            var abstractInstances = new List<string>();
            for (int i = 0; i < typeDefinitions.Count; i++)
            {
                DataValue isAbstract = response.Results[i];
                Assert.That(StatusCode.IsGood(isAbstract.StatusCode), Is.True, $"{typeDefinitions[i].Key}");
                if (isAbstract.WrappedValue.GetBoolean())
                {
                    abstractInstances.Add(
                        $"{typeDefinitions[i].Key}: {string.Join(", ", typeDefinitions[i].Take(3).Select(r => r.NodeId))}");
                }
            }
            Assert.That(abstractInstances, Is.Empty, "Instances must not have an abstract TypeDefinition.");
        }

        // ----------------------------------------------------------------
        // helpers
        // ----------------------------------------------------------------

        private async Task CollectMandatoryPathsAsync(
            NodeId parent,
            List<QualifiedName> path,
            List<(List<QualifiedName> Path, NodeClass NodeClass)> paths)
        {
            List<ReferenceDescription> children = await BrowseAllAsync(
                parent, referenceTypeId: ReferenceTypeIds.Aggregates).ConfigureAwait(false);
            if (children.Count == 0)
            {
                return;
            }
            Dictionary<NodeId, List<ReferenceDescription>> rules = await BrowseManyAsync(
                children.Select(c => new BrowseDescription
                {
                    NodeId = ExpandedNodeId.ToNodeId(c.NodeId, Session.NamespaceUris),
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HasModellingRule,
                    IncludeSubtypes = true,
                    ResultMask = (uint)BrowseResultMask.All
                }).ToList()).ConfigureAwait(false);
            foreach (ReferenceDescription child in children)
            {
                NodeId childId = ExpandedNodeId.ToNodeId(child.NodeId, Session.NamespaceUris);
                bool isMandatory = rules[childId].Any(r =>
                    ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris) == ObjectIds.ModellingRule_Mandatory);
                if (!isMandatory)
                {
                    continue;
                }
                var childPath = new List<QualifiedName>(path) { child.BrowseName };
                paths.Add((childPath, child.NodeClass));
                await CollectMandatoryPathsAsync(childId, childPath, paths).ConfigureAwait(false);
            }
        }

        private async Task<NodeId> FindNamespaceMetadataAsync(string namespaceUri)
        {
            foreach (ReferenceDescription entry in await BrowseAllAsync(ObjectIds.Server_Namespaces).ConfigureAwait(false))
            {
                if (entry.NodeClass != NodeClass.Object)
                {
                    continue;
                }
                NodeId entryId = ExpandedNodeId.ToNodeId(entry.NodeId, Session.NamespaceUris);
                NodeId uriNode = await FindChildAsync(entryId, BrowseNames.NamespaceUri).ConfigureAwait(false);
                if (!uriNode.IsNull &&
                    (await ReadAsync(uriNode).ConfigureAwait(false)).WrappedValue.GetString() == namespaceUri)
                {
                    return entryId;
                }
            }
            return NodeId.Null;
        }

        private async Task<TimeZoneDataType> ReadLocalTimeAsync()
        {
            DataValue value = await ReadAsync(VariableIds.Server_LocalTime).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, $"LocalTime: {value.StatusCode}");
            Assert.That(value.WrappedValue.TryGetValue(out ExtensionObject extension), Is.True);
            Assert.That(extension.TryGetValue(out TimeZoneDataType? timeZone), Is.True);
            return timeZone!;
        }

        private async Task AssertSubtypeAsync(NodeId supertype, NodeId subtype)
        {
            Dictionary<NodeId, NodeId> supertypes = await GetSupertypesAsync().ConfigureAwait(false);
            Assert.That(supertypes.ContainsKey(subtype), Is.True, $"{subtype} must exist in the type system.");
            Assert.That(IsSubtypeOf(subtype, supertype, supertypes), Is.True, $"{subtype} must be a subtype of {supertype}.");
        }

        private static bool IsSubtypeOf(NodeId type, NodeId supertype, Dictionary<NodeId, NodeId> supertypes)
        {
            NodeId current = type;
            for (int depth = 0; depth < 64 && !current.IsNull; depth++)
            {
                if (current == supertype)
                {
                    return true;
                }
                if (!supertypes.TryGetValue(current, out current))
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// Walks the HasSubtype hierarchies of all four type roots once and
        /// returns the supertype of every type (roots map to a null NodeId).
        /// </summary>
        private async Task<Dictionary<NodeId, NodeId>> GetSupertypesAsync()
        {
            if (m_supertypes != null)
            {
                return m_supertypes;
            }
            var supertypes = new Dictionary<NodeId, NodeId>
            {
                [ObjectTypeIds.BaseObjectType] = NodeId.Null,
                [VariableTypeIds.BaseVariableType] = NodeId.Null,
                [DataTypeIds.BaseDataType] = NodeId.Null,
                [ReferenceTypeIds.References] = NodeId.Null
            };
            List<NodeId> frontier = [.. supertypes.Keys];
            while (frontier.Count > 0)
            {
                Dictionary<NodeId, List<ReferenceDescription>> subtypes = await BrowseManyAsync(
                    frontier.Select(n => new BrowseDescription
                    {
                        NodeId = n,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                        IncludeSubtypes = false,
                        ResultMask = (uint)BrowseResultMask.All
                    }).ToList()).ConfigureAwait(false);
                var next = new List<NodeId>();
                foreach (KeyValuePair<NodeId, List<ReferenceDescription>> entry in subtypes)
                {
                    foreach (ReferenceDescription subtype in entry.Value)
                    {
                        NodeId subtypeId = ExpandedNodeId.ToNodeId(subtype.NodeId, Session.NamespaceUris);
                        if (!subtypeId.IsNull && !supertypes.ContainsKey(subtypeId))
                        {
                            supertypes[subtypeId] = entry.Key;
                            next.Add(subtypeId);
                        }
                    }
                }
                frontier = next;
            }
            m_supertypes = supertypes;
            return supertypes;
        }

        /// <summary>
        /// Walks the hierarchy below the Objects and Views folders once and
        /// returns every node reached (the instances of the address space).
        /// </summary>
        private async Task<List<ReferenceDescription>> GetInstancesAsync()
        {
            if (m_instances != null)
            {
                return m_instances;
            }
            var instances = new List<ReferenceDescription>();
            var visited = new HashSet<NodeId> { ObjectIds.ObjectsFolder, ObjectIds.ViewsFolder };
            List<NodeId> frontier = [ObjectIds.ObjectsFolder, ObjectIds.ViewsFolder];
            while (frontier.Count > 0)
            {
                Dictionary<NodeId, List<ReferenceDescription>> children = await BrowseManyAsync(
                    frontier.Select(n => new BrowseDescription
                    {
                        NodeId = n,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }).ToList()).ConfigureAwait(false);
                var next = new List<NodeId>();
                foreach (List<ReferenceDescription> references in children.Values)
                {
                    foreach (ReferenceDescription reference in references)
                    {
                        if (!reference.NodeId.IsAbsolute)
                        {
                            NodeId id = ExpandedNodeId.ToNodeId(reference.NodeId, Session.NamespaceUris);
                            if (!id.IsNull && visited.Add(id))
                            {
                                instances.Add(reference);
                                next.Add(id);
                            }
                        }
                    }
                }
                frontier = next;
            }
            m_instances = instances;
            return instances;
        }

        private async Task<List<NodeId>> ReadDataTypesAsync(List<NodeId> variables, Client.ISession? session = null)
        {
            session ??= Session;
            var dataTypes = new List<NodeId>(variables.Count);
            for (int offset = 0; offset < variables.Count; offset += 1000)
            {
                var batch = variables.Skip(offset).Take(1000)
                    .Select(v => new ReadValueId { NodeId = v, AttributeId = Attributes.DataType }).ToArray();
                ReadResponse response = await session.ReadAsync(
                    null, 0, TimestampsToReturn.Neither, batch.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
                foreach (DataValue value in response.Results)
                {
                    dataTypes.Add(StatusCode.IsGood(value.StatusCode) ? value.WrappedValue.GetNodeId() : NodeId.Null);
                }
            }
            return dataTypes;
        }

        private async Task<List<NodeId>> GetPlaceholderDeclarationsAsync(NodeId modellingRule)
        {
            Dictionary<NodeId, NodeId> rules = await GetModellingRulesAsync().ConfigureAwait(false);
            return rules.Where(r => r.Value == modellingRule).Select(r => r.Key).ToList();
        }

        /// <summary>
        /// Walks the InstanceDeclarations of all ObjectTypes and VariableTypes once
        /// and returns the ModellingRule of each declaration that has one.
        /// </summary>
        private async Task<Dictionary<NodeId, NodeId>> GetModellingRulesAsync()
        {
            if (m_modellingRules != null)
            {
                return m_modellingRules;
            }
            Dictionary<NodeId, NodeId> supertypes = await GetSupertypesAsync().ConfigureAwait(false);
            var types = supertypes.Keys.Where(t =>
                IsSubtypeOf(t, ObjectTypeIds.BaseObjectType, supertypes) ||
                IsSubtypeOf(t, VariableTypeIds.BaseVariableType, supertypes)).ToList();

            var parents = new Dictionary<NodeId, (NodeId Parent, NodeId ReferenceType)>();
            var visited = new HashSet<NodeId>(types);
            List<NodeId> frontier = types;
            while (frontier.Count > 0)
            {
                Dictionary<NodeId, List<ReferenceDescription>> children = await BrowseManyAsync(
                    frontier.Select(n => new BrowseDescription
                    {
                        NodeId = n,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.Aggregates,
                        IncludeSubtypes = true,
                        NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable | NodeClass.Method),
                        ResultMask = (uint)BrowseResultMask.All
                    }).ToList()).ConfigureAwait(false);
                var next = new List<NodeId>();
                foreach (KeyValuePair<NodeId, List<ReferenceDescription>> entry in children)
                {
                    foreach (ReferenceDescription child in entry.Value)
                    {
                        NodeId childId = ExpandedNodeId.ToNodeId(child.NodeId, Session.NamespaceUris);
                        if (!childId.IsNull && visited.Add(childId))
                        {
                            parents[childId] = (entry.Key, child.ReferenceTypeId);
                            next.Add(childId);
                        }
                    }
                }
                frontier = next;
            }

            Dictionary<NodeId, List<ReferenceDescription>> rules = await BrowseManyAsync(
                parents.Keys.Select(n => new BrowseDescription
                {
                    NodeId = n,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HasModellingRule,
                    IncludeSubtypes = true,
                    ResultMask = (uint)BrowseResultMask.All
                }).ToList()).ConfigureAwait(false);
            var result = new Dictionary<NodeId, NodeId>();
            foreach (KeyValuePair<NodeId, List<ReferenceDescription>> entry in rules)
            {
                if (entry.Value.Count > 0)
                {
                    result[entry.Key] = ExpandedNodeId.ToNodeId(entry.Value[0].NodeId, Session.NamespaceUris);
                }
                if (entry.Value.Count > 1)
                {
                    m_multipleRules.Add(entry.Key);
                }
            }
            m_modellingRules = result;
            return result;
        }

        /// <summary>
        /// Returns the subtypes of Structure that are described by a StructureDefinition.
        /// Subtypes of OptionSet have an EnumDefinition instead (Part 3 5.8.3).
        /// </summary>
        private async Task<List<(NodeId Id, NodeId Supertype, StructureDefinition? Definition, bool IsAbstract)>>
            GetStructuresAsync()
        {
            Dictionary<NodeId, NodeId> supertypes = await GetSupertypesAsync().ConfigureAwait(false);
            var structures = supertypes.Keys

                .Where(t => t != DataTypeIds.Structure &&
                    t != DataTypeIds.Union &&
                    IsSubtypeOf(t, DataTypeIds.Structure, supertypes) &&
                    (t == DataTypeIds.OptionSet || !IsSubtypeOf(t, DataTypeIds.OptionSet, supertypes)))
                .ToList();
            var result = new List<(NodeId, NodeId, StructureDefinition?, bool)>();
            for (int offset = 0; offset < structures.Count; offset += 500)
            {
                var batch = structures.Skip(offset).Take(500).ToList();
                var reads = batch.SelectMany(t => new[]
                {
                    new ReadValueId { NodeId = t, AttributeId = Attributes.DataTypeDefinition },
                    new ReadValueId { NodeId = t, AttributeId = Attributes.IsAbstract }
                }).ToArray();
                ReadResponse response = await Session.ReadAsync(
                    null, 0, TimestampsToReturn.Neither, reads.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
                for (int i = 0; i < batch.Count; i++)
                {
                    StructureDefinition? definition = null;
                    if (response.Results[2 * i].WrappedValue.TryGetValue(out ExtensionObject extension))
                    {
                        extension.TryGetValue(out definition);
                    }
                    result.Add((batch[i], supertypes[batch[i]], definition,
                        response.Results[(2 * i) + 1].WrappedValue.GetBoolean()));
                }
            }
            return result;
        }
    }
}
