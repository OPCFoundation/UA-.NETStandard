// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Fluent
{
    /// <summary>
    /// Covers the node-creation surface on <see cref="INodeManagerBuilder"/>:
    /// staging, NodeId assignment, parenting and registration.
    /// </summary>
    [TestFixture]
    [Category("Fluent")]
    public sealed class NodeManagerBuilderAuthoringTests
    {
        private const string kNamespaceUri = "http://opcfoundation.org/UA/Authoring/";

        [Test]
        public async Task AddFolderRegistersNodeUnderObjectsFolderAsync()
        {
            using var manager = new AuthoringTestManager(
                builder => builder.AddFolder("Machines"));
            await manager.BuildAsync().ConfigureAwait(false);

            NodeState folder = manager.FindByBrowseName("Machines");
            Assert.Multiple(() =>
            {
                Assert.That(folder, Is.InstanceOf<FolderState>());
                Assert.That(folder.NodeId.NamespaceIndex, Is.EqualTo(manager.TestNamespaceIndex));
                Assert.That(
                    HasInverseReference(folder, ReferenceTypeIds.Organizes, ObjectIds.ObjectsFolder),
                    Is.True,
                    "the default parent is mirrored as an inverse Organizes reference");
            });
        }

        [Test]
        public async Task NodeIdsAreAssignedBeforeTheBuilderIsReturnedAsync()
        {
            NodeId folderId = NodeId.Null;
            NodeId variableId = NodeId.Null;

            using var manager = new AuthoringTestManager(builder =>
            {
                INodeBuilder<FolderState> folder = builder.AddFolder("Machines");
                folderId = folder.Node.NodeId;
                IVariableBuilder<int> variable = builder.AddVariable<int>(
                    "Speed",
                    folderId);
                variableId = variable.Node.NodeId;
            });
            await manager.BuildAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(folderId.IsNull, Is.False);
                Assert.That(variableId.IsNull, Is.False);
                Assert.That(manager.ContainsPredefined(folderId), Is.True);
                Assert.That(manager.ContainsPredefined(variableId), Is.True);
            });
        }

        [Test]
        public async Task ParentByNodeIdNestsTheChildUnderTheAuthoredParentAsync()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                INodeBuilder<FolderState> folder = builder.AddFolder("Machines");
                builder.AddObject("Press", folder.Node.NodeId);
            });
            await manager.BuildAsync().ConfigureAwait(false);

            var folder = (FolderState)manager.FindByBrowseName("Machines");
            NodeState press = manager.FindByBrowseName("Press");
            Assert.Multiple(() =>
            {
                Assert.That(((BaseInstanceState)press).Parent, Is.SameAs(folder));
                Assert.That(
                    ((BaseInstanceState)press).ReferenceTypeId,
                    Is.EqualTo(ReferenceTypeIds.HasComponent));
            });
        }

        [Test]
        public async Task AddVariableDerivesDataTypeFromTheClrTypeAsync()
        {
            using var manager = new AuthoringTestManager(
                builder => builder.AddVariable<double>("Pressure"));
            await manager.BuildAsync().ConfigureAwait(false);

            var variable = (BaseDataVariableState)manager.FindByBrowseName("Pressure");
            Assert.Multiple(() =>
            {
                Assert.That(variable.DataType, Is.EqualTo(DataTypeIds.Double));
                Assert.That(variable.ValueRank, Is.EqualTo(ValueRanks.Scalar));
            });
        }

        [Test]
        public async Task AddMethodCreatesAnExecutableMethodAsync()
        {
            using var manager = new AuthoringTestManager(
                builder => builder.AddMethod("Start"));
            await manager.BuildAsync().ConfigureAwait(false);

            var method = (MethodState)manager.FindByBrowseName("Start");
            Assert.Multiple(() =>
            {
                Assert.That(method.Executable, Is.True);
                Assert.That(method.UserExecutable, Is.True);
            });
        }

        [Test]
        public async Task AddKeepsCustomStateTypesStronglyTypedAsync()
        {
            CustomObjectState? staged = null;

            using var manager = new AuthoringTestManager(builder =>
            {
                var node = new CustomObjectState(null)
                {
                    BrowseName = new QualifiedName("Custom", builder.Context.NamespaceUris
                        .GetIndexOrAppend(kNamespaceUri)),
                    DisplayName = new LocalizedText("Custom")
                };
                INodeBuilder<CustomObjectState> added = builder.Add(node);
                staged = added.Node;
            });
            await manager.BuildAsync().ConfigureAwait(false);

            Assert.That(staged, Is.Not.Null);
            Assert.That(manager.FindByBrowseName("Custom"), Is.SameAs(staged));
        }

        [Test]
        public async Task FactoryOverloadReceivesTheResolvedAuthoredParentAsync()
        {
            NodeState? observedParent = null;
            NodeId folderId = NodeId.Null;

            using var manager = new AuthoringTestManager(builder =>
            {
                INodeBuilder<FolderState> folder = builder.AddFolder("Machines");
                folderId = folder.Node.NodeId;
                builder.Add(
                    parent =>
                    {
                        observedParent = parent;
                        return new CustomObjectState(parent)
                        {
                            BrowseName = new QualifiedName(
                                "Child",
                                builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri))
                        };
                    },
                    folderId);
            });
            await manager.BuildAsync().ConfigureAwait(false);

            Assert.That(observedParent, Is.SameAs(manager.FindByBrowseName("Machines")));
            Assert.That(manager.FindByBrowseName("Child"), Is.Not.Null);
        }

        [Test]
        public async Task FactoryOverloadPassesAnIdentityProxyForAnExternalParentAsync()
        {
            NodeId observedParentId = NodeId.Null;

            using var manager = new AuthoringTestManager(builder => builder.Add(
                parent =>
                {
                    observedParentId = parent!.NodeId;
                    return new CustomObjectState(parent)
                    {
                        BrowseName = new QualifiedName(
                            "Detached",
                            builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri))
                    };
                }));
            await manager.BuildAsync().ConfigureAwait(false);

            NodeState node = manager.FindByBrowseName("Detached");
            Assert.Multiple(() =>
            {
                Assert.That(observedParentId, Is.EqualTo(ObjectIds.ObjectsFolder));
                Assert.That(
                    ((BaseInstanceState)node).Parent,
                    Is.Null,
                    "the identity proxy must not survive as a real parent");
                Assert.That(
                    HasInverseReference(
                        node,
                        ReferenceTypeIds.HasComponent,
                        ObjectIds.ObjectsFolder),
                    Is.True,
                    "BaseObjectState(parent) already chose HasComponent for the proxy parent");
            });
        }

        [Test]
        public async Task AddRootKeepsExistingReferencesAndSkipsTheObjectsFolderAsync()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("Root", ns),
                    BrowseName = new QualifiedName("Root", ns),
                    DisplayName = new LocalizedText("Root")
                };
                root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.RootFolder);
                builder.AddRoot(root);
            });
            await manager.BuildAsync().ConfigureAwait(false);

            NodeState root = manager.FindByBrowseName("Root");
            Assert.Multiple(() =>
            {
                Assert.That(
                    HasInverseReference(root, ReferenceTypeIds.Organizes, ObjectIds.RootFolder),
                    Is.True);
                Assert.That(
                    HasInverseReference(root, ReferenceTypeIds.Organizes, ObjectIds.ObjectsFolder),
                    Is.False,
                    "AddRoot does not synthesize an Objects-folder parent");
            });
        }

        [Test]
        public async Task TryGetNodeResolvesANodeThatIsNotRegisteredYet()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                INodeBuilder<FolderState> folder = builder.AddFolder("Machines");

                Assert.Multiple(() =>
                {
                    Assert.That(
                        builder.TryGetNode(folder.Node.NodeId, out NodeState? staged),
                        Is.True);
                    Assert.That(staged, Is.SameAs(folder.Node));
                    Assert.That(
                        builder.TryGetNode(new NodeId("Absent", 9), out NodeState? missing),
                        Is.False);
                    Assert.That(missing, Is.Null);
                    Assert.That(builder.TryGetNode(NodeId.Null, out _), Is.False);
                });
            });

            await Assert.DoesNotThrowAsync(async () => await manager.BuildAsync().ConfigureAwait(false));
        }

        [Test]
        public async Task ReadHandlersKeyedByIdFireForAuthoredNodesAsync()
        {
            NodeId variableId = NodeId.Null;

            using var manager = new AuthoringTestManager(builder =>
            {
                IVariableBuilder<int> variable = builder.AddVariable<int>("Counter");
                variableId = variable.Node.NodeId;
                variable.OnRead(() => 42);
            });
            await manager.BuildAsync().ConfigureAwait(false);

            // The handler must sit on the instance that ended up registered
            // under the id the builder handed back during Configure.
            var node = (BaseDataVariableState)manager.FindById(variableId);
            Assert.That(node.ValueSource, Is.InstanceOf<CallbackValueSource>());

            (ServiceResult result, Variant value) = await node.InvokeValueReadAsync(
                manager.TestSystemContext).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result), Is.True);
                Assert.That(value.TryGetValue(out int read), Is.True);
                Assert.That(read, Is.EqualTo(42));
            });
        }

        [Test]
        public async Task AuthoredVariablesReportGoodOnceTheyHaveAValueOrAReadHandlerAsync()
        {
            BaseVariableState typed = null!;
            BaseVariableState raw = null!;
            BaseVariableState assigned = null!;
            BaseVariableState writeOnly = null!;
            BaseVariableState empty = null!;

            using var manager = new AuthoringTestManager(builder =>
            {
                typed = builder.AddVariable<int>("Typed").OnRead(() => 42).Node;
                IVariableBuilder<int> callback = builder.AddVariable<int>("Raw");
                callback.OnRead((_, _, _) =>
                    new ValueTask<ValueReadResult>(new ValueReadResult(Variant.From(42))));
                raw = callback.Node;
                IVariableBuilder<int> stored = builder.AddVariable<int>("Assigned");
                stored.Node.Value = 42;
                assigned = stored.Node;
                writeOnly = builder.AddVariable<int>("WriteOnly").OnWrite((int _) => { }).Node;
                empty = builder.AddVariable<int>("Empty").Node;
            });
            await manager.BuildAsync().ConfigureAwait(false);

            foreach (BaseVariableState variable in new[] { typed, raw, assigned })
            {
                DataValue value = await ReadAsync(variable).ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good), variable.BrowseName.Name);
                Assert.That(value.WrappedValue.TryGetValue(out int read), Is.True, variable.BrowseName.Name);
                Assert.That(read, Is.EqualTo(42), variable.BrowseName.Name);
            }
            foreach (BaseVariableState variable in new[] { writeOnly, empty })
            {
                DataValue value = await ReadAsync(variable).ConfigureAwait(false);
                Assert.That(
                    value.StatusCode,
                    Is.EqualTo(StatusCodes.BadWaitingForInitialData),
                    variable.BrowseName.Name);
            }

            async Task<DataValue> ReadAsync(BaseVariableState variable)
            {
                (_, DataValue value) = await variable.ReadAttributeAsync(
                    manager.TestSystemContext,
                    Attributes.Value,
                    NumericRange.Null,
                    QualifiedName.Null,
                    new DataValue(Variant.Null),
                    CancellationToken.None).ConfigureAwait(false);
                return value;
            }
        }

        /// <summary>
        /// How a variable was saved before a test uses it.
        /// </summary>
        public enum SavedAs
        {
            /// <summary>It was not saved.</summary>
            Nothing,

            /// <summary>In the binary format.</summary>
            Binary,

            /// <summary>In the XML format.</summary>
            Xml
        }

        /// <summary>
        /// A status the application has assigned stays when a read handler is added, also when it is the one a
        /// new variable has by itself. That also holds for a variable that was saved and loaded.
        /// </summary>
        [Test]
        public void ReadHandlerKeepsAnAssignedStatus(
            [Values] bool isWaiting, [Values] bool isProperty, [Values] SavedAs format, [Values] bool hasValue)
        {
            StatusCode assigned = isWaiting ? StatusCodes.BadWaitingForInitialData : StatusCodes.UncertainInitialValue;
            BaseVariableState variable = Create();
            BaseVariableState untouched = Create();
            if (hasValue)
            {
                variable.Value = Variant.From(7);
            }
            variable.StatusCode = assigned;
            variable.AccessLevel = AccessLevels.CurrentReadOrWrite;
            variable = Reload(variable);
            untouched = Reload(untouched);
            Assert.That(variable.StatusCode, Is.EqualTo(assigned));
            Assert.That(variable.AccessLevel, Is.EqualTo(AccessLevels.CurrentReadOrWrite));
            Assert.That(variable.Value.IsNull, Is.Not.EqualTo(hasValue));
            Assert.That(untouched.StatusCode, Is.EqualTo(StatusCodes.BadWaitingForInitialData));

            FluentValueSlots.AddCallback(variable, ReadAsync, null);
            FluentValueSlots.AddCallback(untouched, ReadAsync, null);

            Assert.That(variable.StatusCode, Is.EqualTo(assigned));
            Assert.That(untouched.StatusCode, Is.EqualTo(StatusCodes.Good));

            BaseVariableState Create()
            {
                var parent = new BaseObjectState(null);
                return isProperty ? new PropertyState(parent) : new BaseDataVariableState(parent);
            }

            BaseVariableState Reload(BaseVariableState saved)
            {
                if (format == SavedAs.Nothing)
                {
                    return saved;
                }
                saved.NodeId = new NodeId("Variable", 1);
                saved.BrowseName = new QualifiedName("Variable", 1);
                saved.SymbolicName = "Variable";
                var context = new SystemContext(NUnitTelemetryContext.Create())
                {
                    NamespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/", "urn:test"]),
                    ServerUris = new StringTable()
                };
                BaseVariableState loaded = Create();
                using var stream = new MemoryStream();
                if (format == SavedAs.Binary)
                {
                    saved.SaveAsBinary(context, stream);
                    stream.Position = 0;
                    loaded.LoadAsBinary(context, stream);
                }
                else
                {
                    saved.SaveAsXml(context, stream);
                    using var written = new MemoryStream(stream.ToArray());
                    loaded.LoadFromXml(context, written);
                }
                return loaded;
            }

            static ValueTask<ValueReadResult> ReadAsync(
                NodeCallbackContext context, BaseVariableState node, ValueReadRequest request)
            {
                return new ValueTask<ValueReadResult>(new ValueReadResult(Variant.From(42)));
            }
        }

        [Test]
        public async Task AuthoredNodesAreVisibleToBrowsePathAndNodeIdLookupsAsync()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                INodeBuilder<FolderState> folder = builder.AddFolder("Machines");
                builder.AddObject("Press", folder.Node.NodeId);

                Assert.Multiple(() =>
                {
                    Assert.That(builder.Node("Machines/Press").Node.BrowseName.Name, Is.EqualTo("Press"));
                    Assert.That(
                        builder.Node(folder.Node.NodeId).Node,
                        Is.SameAs(folder.Node));
                });
            });

            await manager.BuildAsync().ConfigureAwait(false);
            Assert.That(manager.FindByBrowseName("Press"), Is.Not.Null);
        }

        [Test]
        public async Task QualifiedNameOverloadRejectsNamespaceZero()
        {
            using var manager = new AuthoringTestManager(
                builder => builder.AddFolder(new QualifiedName("Machines", 0)));

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadBrowseNameInvalid));
        }

        [Test]
        public async Task DuplicateNodeIdIsRejected()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                builder.AddRoot(new BaseObjectState(null)
                {
                    NodeId = new NodeId("Duplicate", ns),
                    BrowseName = new QualifiedName("First", ns)
                });
                builder.AddRoot(new BaseObjectState(null)
                {
                    NodeId = new NodeId("Duplicate", ns),
                    BrowseName = new QualifiedName("Second", ns)
                });
            });

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdExists));
        }

        [Test]
        public async Task ParentInAnOwnedNamespaceMustBeAuthoredFirst()
        {
            using var manager = new AuthoringTestManager(builder => builder.AddObject(
                "Orphan",
                new NodeId("NeverAdded", builder.Context.NamespaceUris.GetIndexOrAppend(
                    kNamespaceUri))));

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task NamespaceZeroNodeIdsAreRejected()
        {
            using var manager = new AuthoringTestManager(builder => builder.AddRoot(
                new BaseObjectState(null)
                {
                    NodeId = new NodeId("InBaseNamespace", 0),
                    BrowseName = new QualifiedName("InBaseNamespace", 1)
                }));

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public async Task AddingAfterRegistrationIsRejectedAsync()
        {
            INodeManagerBuilder? retained = null;
            using var manager = new AuthoringTestManager(builder => retained = builder);
            await manager.BuildAsync().ConfigureAwait(false);

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => retained!.AddFolder("TooLate"))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task RegisteringTwiceIsRejectedAsync()
        {
            using var manager = new AuthoringTestManager(builder => builder.AddFolder("Machines"));
            await manager.BuildAsync().ConfigureAwait(false);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.RegisterAgainAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task ManagerWithoutAuthoredNodesRegistersNothingAsync()
        {
            using var manager = new AuthoringTestManager(_ => { });
            await manager.BuildAsync().ConfigureAwait(false);

            Assert.That(manager.PredefinedNodeCount, Is.Zero);
        }


        [Test]
        public async Task QualifiedNameOverloadsCreateInTheGivenNamespaceAsync()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                builder.AddObject(new QualifiedName("Press", ns));
                builder.AddVariable<int>(new QualifiedName("Count", ns));
                builder.AddMethod(new QualifiedName("Halt", ns));
            });
            await manager.BuildAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(manager.FindByBrowseName("Press"), Is.InstanceOf<BaseObjectState>());
                Assert.That(manager.FindByBrowseName("Count"), Is.InstanceOf<BaseDataVariableState>());
                Assert.That(manager.FindByBrowseName("Halt"), Is.InstanceOf<MethodState>());
            });
        }

        [Test]
        public async Task AddObjectAppliesAnExplicitTypeDefinitionAsync()
        {
            using var manager = new AuthoringTestManager(
                builder => builder.AddObject("Press", default, ObjectTypeIds.FolderType));
            await manager.BuildAsync().ConfigureAwait(false);

            var press = (BaseObjectState)manager.FindByBrowseName("Press");
            Assert.That(press.TypeDefinitionId, Is.EqualTo(ObjectTypeIds.FolderType));
        }

        [Test]
        public async Task CreatedNodesAreVisibleToTypeAndDataTypeLookups()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                builder.AddObject("Press", default, ObjectTypeIds.FolderType);
                builder.AddVariable<float>("Ratio");

                Assert.Multiple(() =>
                {
                    Assert.That(
                        builder.NodeFromTypeId(ObjectTypeIds.FolderType).Node.BrowseName.Name,
                        Is.EqualTo("Press"));
                    Assert.That(
                        builder.VariableFromDataTypeId<float>(DataTypeIds.Float).Node.BrowseName.Name,
                        Is.EqualTo("Ratio"));
                });
            });

            await Assert.DoesNotThrowAsync(async () => await manager.BuildAsync().ConfigureAwait(false));
        }

        [Test]
        public async Task GrandchildrenAreRegisteredWithTheirRootAsync()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                INodeBuilder<FolderState> plant = builder.AddFolder("Plant");
                INodeBuilder<BaseObjectState> line = builder.AddObject(
                    "Line",
                    plant.Node.NodeId);
                builder.AddVariable<int>("Speed", line.Node.NodeId);
            });
            await manager.BuildAsync().ConfigureAwait(false);

            NodeState speed = manager.FindByBrowseName("Speed");
            Assert.Multiple(() =>
            {
                // One root registered; the subtree came along with it.
                Assert.That(manager.PredefinedNodeCount, Is.EqualTo(3));
                Assert.That(
                    ((BaseInstanceState)speed).Parent!.BrowseName.Name,
                    Is.EqualTo("Line"));
                Assert.That(speed.NodeId.NamespaceIndex, Is.EqualTo(manager.TestNamespaceIndex));
            });
        }

        [Test]
        public async Task AddingAnExistingChildDoesNotDuplicateItAsync()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                var parent = new BaseObjectState(null)
                {
                    NodeId = new NodeId("Parent", ns),
                    BrowseName = new QualifiedName("Parent", ns)
                };
                var child = new BaseDataVariableState(parent)
                {
                    NodeId = new NodeId("Parent.Child", ns),
                    BrowseName = new QualifiedName("Child", ns),
                    DataType = DataTypeIds.Int32,
                    ValueRank = ValueRanks.Scalar
                };
                parent.AddChild(child);
                builder.AddRoot(parent);

                // Re-adding the same instance against the same parent must not
                // append a second child entry.
                builder.Add(child, parent.NodeId);
            });
            await manager.BuildAsync().ConfigureAwait(false);

            var parentNode = (BaseObjectState)manager.FindByBrowseName("Parent");
            var children = new List<BaseInstanceState>();
            parentNode.GetChildren(manager.TestSystemContext, children);
            Assert.That(children, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task AddRootIsIdempotentForTheSameInstanceAsync()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("Root", ns),
                    BrowseName = new QualifiedName("Root", ns)
                };
                builder.AddRoot(root);
                builder.AddRoot(root);
            });
            await manager.BuildAsync().ConfigureAwait(false);

            Assert.That(manager.PredefinedNodeCount, Is.EqualTo(1));
        }

        [Test]
        public async Task NullArgumentsAreRejected()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                Assert.Multiple(() =>
                {
                    Assert.Throws<ArgumentNullException>(
                        () => builder.Add((Func<NodeState?, BaseObjectState>)null!));
                    Assert.Throws<ArgumentNullException>(
                        () => builder.Add((BaseObjectState)null!));
                    Assert.Throws<ArgumentNullException>(
                        () => builder.AddRoot((BaseObjectState)null!));
                });
            });

            await Assert.DoesNotThrowAsync(async () => await manager.BuildAsync().ConfigureAwait(false));
        }

        [Test]
        public async Task RegisterAuthoredNodesRejectsANullRegisterDelegate()
        {
            using var manager = new AuthoringTestManager(_ => { });
            NodeManagerBuilder builder = manager.CreateBuilder();

            await Assert.ThrowsAsync<ArgumentNullException>(
                async () => await builder
                    .RegisterAuthoredNodesAsync(null!)
                    .ConfigureAwait(false));
        }

        [Test]
        public async Task AddingAfterRegistrationButBeforeSealIsRejectedAsync()
        {
            using var manager = new AuthoringTestManager(_ => { });
            NodeManagerBuilder builder = manager.CreateBuilder();
            await builder
                .RegisterAuthoredNodesAsync((_, _) => default)
                .ConfigureAwait(false);

            // The builder is registered but not sealed, so this is the
            // "graph already handed over" guard rather than the seal guard.
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => builder.AddFolder("TooLate"))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        /// <summary>
        /// The ordinary startup handoff remains one-shot after a later root fails.
        /// </summary>
        [Test]
        public async Task OrdinaryRegistrationFailureStillRejectsASecondHandoffAsync()
        {
            using var manager = new AuthoringTestManager(_ => { });
            NodeManagerBuilder builder = manager.CreateBuilder();
            builder.AddFolder("First");
            builder.AddFolder("Second");
            int calls = 0;
            var failure = new InvalidOperationException("Injected second-root failure.");
            ValueTask RegisterAsync(NodeState node, CancellationToken cancellationToken)
            {
                calls++;
                if (calls == 2)
                {
                    throw failure;
                }
                return default;
            }

            InvalidOperationException? observed = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await builder.RegisterAuthoredNodesAsync(RegisterAsync).ConfigureAwait(false));
            Assert.That(observed, Is.SameAs(failure));
            ServiceResultException? rejected = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await builder.RegisterAuthoredNodesAsync(RegisterAsync).ConfigureAwait(false));
            Assert.Multiple(() =>
            {
                Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(calls, Is.EqualTo(2), "Private preparation must abort rather than resume implicitly.");
            });
        }

        /// <summary>
        /// Explicit resumption retains completed roots across cancellation between roots or a failed root callback.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ResumableRegistrationRetainsItsCursorAndRejectsFurtherAuthoringAsync(bool cancel)
        {
            using var manager = new AuthoringTestManager(_ => { });
            NodeManagerBuilder builder = manager.CreateBuilder();
            NodeId first = builder.AddFolder("First").Node.NodeId;
            NodeId second = builder.AddFolder("Second").Node.NodeId;
            var calls = new List<NodeId>();
            using var cancellation = new CancellationTokenSource();
            var failure = new InvalidOperationException("Injected second-root failure.");
            bool inject = true;
            ValueTask RegisterAsync(NodeState node, CancellationToken cancellationToken)
            {
                calls.Add(node.NodeId);
                if (inject && node.NodeId == (cancel ? first : second))
                {
                    inject = false;
                    if (cancel)
                    {
                        cancellation.Cancel();
                    }
                    else
                    {
                        throw failure;
                    }
                }
                return default;
            }

            if (cancel)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(async () => await builder
                    .ResumeAuthoredNodesRegistrationAsync(RegisterAsync, cancellation.Token).ConfigureAwait(false));
                Assert.That(calls, Is.EqualTo(new[] { first }));
            }
            else
            {
                InvalidOperationException? observed = await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await builder.ResumeAuthoredNodesRegistrationAsync(
                        RegisterAsync, cancellation.Token).ConfigureAwait(false));
                Assert.That(observed, Is.SameAs(failure));
                Assert.That(calls, Is.EqualTo(new[] { first, second }));
            }
            ServiceResultException? rejected = Assert.Throws<ServiceResultException>(
                () => builder.AddFolder("TooLate"));
            Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));

            await builder.ResumeAuthoredNodesRegistrationAsync(RegisterAsync, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(calls, Is.EqualTo(cancel ? new[] { first, second } : new[] { first, second, second }));
        }

        /// <summary>
        /// Completing an empty or nonempty resumable pass still closes its handoff permanently.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CompletedResumableRegistrationRejectsAnotherHandoffAsync(bool empty)
        {
            using var manager = new AuthoringTestManager(_ => { });
            NodeManagerBuilder builder = manager.CreateBuilder();
            if (!empty)
            {
                builder.AddFolder("OnlyRoot");
            }
            int calls = 0;
            ValueTask RegisterAsync(NodeState node, CancellationToken cancellationToken)
            {
                calls++;
                return default;
            }
            await builder.ResumeAuthoredNodesRegistrationAsync(RegisterAsync, CancellationToken.None)
                .ConfigureAwait(false);

            ServiceResultException? rejected = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await builder.ResumeAuthoredNodesRegistrationAsync(
                    RegisterAsync, CancellationToken.None).ConfigureAwait(false));
            Assert.Multiple(() =>
            {
                Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(calls, Is.EqualTo(empty ? 0 : 1));
            });
        }

        [Test]
        public async Task EmptyBrowseNamesAreRejected()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                Assert.Multiple(() =>
                {
                    Assert.That(
                        Assert.Throws<ServiceResultException>(
                            () => builder.AddFolder(string.Empty))!.StatusCode,
                        Is.EqualTo(StatusCodes.BadBrowseNameInvalid));
                    Assert.That(
                        Assert.Throws<ServiceResultException>(
                            () => builder.AddFolder(default(QualifiedName)))!.StatusCode,
                        Is.EqualTo(StatusCodes.BadBrowseNameInvalid));
                });
            });

            await Assert.DoesNotThrowAsync(async () => await manager.BuildAsync().ConfigureAwait(false));
        }

        [Test]
        public async Task ANodeWithoutABrowseNameIsRejected()
        {
            using var manager = new AuthoringTestManager(builder => builder.AddRoot(
                new BaseObjectState(null)
                {
                    NodeId = new NodeId("NoBrowseName", 2)
                }));

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadBrowseNameInvalid));
        }

        [Test]
        public async Task ANonInstanceNodeCannotBeGivenAParent()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                INodeBuilder<FolderState> folder = builder.AddFolder("Machines");
                builder.Add(
                    new BaseObjectTypeState
                    {
                        NodeId = new NodeId("SomeType", ns),
                        BrowseName = new QualifiedName("SomeType", ns)
                    },
                    folder.Node.NodeId);
            });

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeClassInvalid));
        }

        [Test]
        public async Task AParentIdThatContradictsAnExistingParentIsRejected()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                INodeBuilder<FolderState> a = builder.AddFolder("A");
                INodeBuilder<FolderState> b = builder.AddFolder("B");

                var child = new BaseObjectState(a.Node)
                {
                    NodeId = new NodeId("Child", ns),
                    BrowseName = new QualifiedName("Child", ns)
                };
                builder.Add(child, b.Node.NodeId);
            });

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task AnExistingParentWithoutANodeIdIsRejected()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                var parent = new BaseObjectState(null)
                {
                    BrowseName = new QualifiedName("Unidentified", ns)
                };
                builder.Add(new BaseObjectState(parent)
                {
                    BrowseName = new QualifiedName("Child", ns)
                });
            });

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public async Task AnExistingParentOutsideTheGraphIsRejected()
        {
            using var manager = new AuthoringTestManager(builder =>
            {
                ushort ns = builder.Context.NamespaceUris.GetIndexOrAppend(kNamespaceUri);
                var parent = new BaseObjectState(null)
                {
                    NodeId = new NodeId("Stranger", ns),
                    BrowseName = new QualifiedName("Stranger", ns)
                };
                builder.Add(new BaseObjectState(parent)
                {
                    BrowseName = new QualifiedName("Child", ns)
                });
            });

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task ANodeIdInAnUnownedNamespaceIsRejected()
        {
            using var manager = new AuthoringTestManager(builder => builder.AddRoot(
                new BaseObjectState(null)
                {
                    NodeId = new NodeId("Foreign", 99),
                    BrowseName = new QualifiedName("Foreign", 99)
                }));

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.BuildAsync().ConfigureAwait(false)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public void CollidingWithAPredefinedNodeIsRejected()
        {
            using var manager = new AuthoringTestManager(_ => { });
            NodeId taken = new("Taken", manager.TestNamespaceIndex);
            manager.SeedPredefinedNode(taken);

            NodeManagerBuilder builder = manager.CreateBuilder();
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => builder.AddRoot(new BaseObjectState(null)
                {
                    NodeId = taken,
                    BrowseName = new QualifiedName("Taken", manager.TestNamespaceIndex)
                }))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdExists));
        }

        [Test]
        public void ANodeIdFactoryThatAssignsNothingIsReported()
        {
            using var manager = new AuthoringTestManager(_ => { });
            manager.UseNullNodeIdFactory();

            NodeManagerBuilder builder = manager.CreateBuilder();
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => builder.AddFolder("Machines"))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
        }

        [Test]
        public void CreationRequiresAnAsyncCustomNodeManagerBackedBuilder()
        {
            var builder = new NodeManagerBuilder(
                new SystemContext(telemetry: null!) { NodeIdFactory = new FixedNodeIdFactory() },
                Mock.Of<IAsyncNodeManager>(),
                defaultNamespaceIndex: 2,
                rootResolver: _ => null!,
                nodeIdResolver: _ => null!,
                typeIdResolver: _ => []);

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => builder.AddFolder("Machines"))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
        }

        private sealed class FixedNodeIdFactory : INodeIdFactory
        {
            public NodeId New(ISystemContext context, NodeState node)
            {
                return new NodeId(node.BrowseName.Name!, 2);
            }
        }

        private sealed class NullNodeIdFactory : INodeIdFactory
        {
            public NodeId New(ISystemContext context, NodeState node)
            {
                return NodeId.Null;
            }
        }


        [Test]
        public async Task ASubtreeMaterialisedFromATypeModelIsRebasedOffTheDeclarationIdsAsync()
        {
            // NodeState.Create(..., assignNodeIds: false) leaves every child
            // carrying its declaration NodeId: non-null, and in the model's own
            // namespace rather than ns 0. Staging must rebase those before the
            // per-node builder is handed back, otherwise the ids collide with
            // the type-model nodes already in PredefinedNodes.
            using var manager = new AuthoringTestManager(_ => { });
            ushort ns = manager.TestNamespaceIndex;
            NodeId declarationId = new("Declaration.Child", ns);
            manager.SeedTypeHierarchyNode(declarationId);

            NodeManagerBuilder builder = manager.CreateBuilder();
            var instance = new BaseObjectState(null)
            {
                BrowseName = new QualifiedName("Instance", ns)
            };
            var child = new BaseDataVariableState(instance)
            {
                NodeId = declarationId,
                BrowseName = new QualifiedName("Child", ns),
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.Scalar
            };
            instance.AddChild(child);

            INodeBuilder<BaseObjectState> staged = builder.Add(instance);
            await manager.RegisterAsync(builder).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    child.NodeId,
                    Is.Not.EqualTo(declarationId),
                    "the child must be rebased off the declaration id");
                Assert.That(
                    manager.ContainsPredefined(child.NodeId),
                    Is.True,
                    "the rebased child must be the id that got registered");
                Assert.That(
                    manager.ContainsPredefined(staged.Node.NodeId),
                    Is.True);
            });
        }

        [Test]
        public async Task ASubtreeMaterialisedFromAStandardTypeIsRebasedOffTheDeclarationIdsAsync()
        {
            // The same case as above, except the type is a standard one, so
            // its declaration ids are in namespace 0. Those belong to the
            // server node manager rather than to this manager's PredefinedNodes,
            // where the declaration-collision check looks, so the namespace-0
            // test is the only thing that can catch them - on the root as
            // much as on its children.
            using var manager = new AuthoringTestManager(_ => { });
            ushort ns = manager.TestNamespaceIndex;

            NodeManagerBuilder builder = manager.CreateBuilder();
            var instance = new BaseObjectState(null)
            {
                NodeId = ObjectIds.Server_ServerCapabilities,
                BrowseName = new QualifiedName("Capabilities", ns)
            };
            var child = new BaseDataVariableState(instance)
            {
                NodeId = VariableIds.Server_ServerCapabilities_MaxBrowseContinuationPoints,
                BrowseName = new QualifiedName("MaxBrowseContinuationPoints", ns),
                DataType = DataTypeIds.UInt16,
                ValueRank = ValueRanks.Scalar
            };
            instance.AddChild(child);

            INodeBuilder<BaseObjectState> staged = builder.Add(instance);
            await manager.RegisterAsync(builder).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                // the root is the half that regressed: exempting it from the
                // namespace-0 test also disabled the test for every
                // descendant, because the test read the root's namespace.
                Assert.That(
                    staged.Node.NodeId.NamespaceIndex,
                    Is.EqualTo(ns),
                    "the root must be rebased off the namespace-0 declaration id");
                Assert.That(
                    child.NodeId.NamespaceIndex,
                    Is.EqualTo(ns),
                    "the child must be rebased off the namespace-0 declaration id");
                Assert.That(manager.ContainsPredefined(staged.Node.NodeId), Is.True);
                Assert.That(manager.ContainsPredefined(child.NodeId), Is.True);
            });
        }

        [Test]
        public async Task AddObjectOnAParentQualifiesAStringNameWithTheBuilderNamespaceAsync()
        {
            NodeState? child = null;

            using var manager = new AuthoringTestManager(builder =>
            {
                INodeBuilder<FolderState> folder = builder.AddFolder("Machines");
                child = folder.AddObject("Press").Node;
            });
            await manager.BuildAsync().ConfigureAwait(false);

            Assert.That(
                child!.BrowseName.NamespaceIndex,
                Is.EqualTo(manager.TestNamespaceIndex),
                "the string overload qualifies with the builder's own namespace");
        }

        [Test]
        public void AddObjectOnAParentRefusesANamespaceZeroBrowseName()
        {
            using var manager = new AuthoringTestManager(_ => { });
            NodeManagerBuilder builder = manager.CreateBuilder();
            INodeBuilder<FolderState> folder = builder.AddFolder("Machines");

            Assert.Multiple(() =>
            {
                // namespace 0 is the OPC UA namespace, which no NodeManager
                // owns, so authoring into it is refused rather than accepted
                // and silently attributed to someone else.
                ServiceResultException namespaceZero = Assert.Throws<ServiceResultException>(
                    () => folder.AddObject(new QualifiedName("Press")))!;
                Assert.That(
                    namespaceZero.StatusCode,
                    Is.EqualTo(StatusCodes.BadBrowseNameInvalid));

                ServiceResultException empty = Assert.Throws<ServiceResultException>(
                    () => folder.AddObject(default(QualifiedName)))!;
                Assert.That(empty.StatusCode, Is.EqualTo(StatusCodes.BadBrowseNameInvalid));

                ServiceResultException emptyString = Assert.Throws<ServiceResultException>(
                    () => folder.AddObject(string.Empty))!;
                Assert.That(emptyString.StatusCode, Is.EqualTo(StatusCodes.BadBrowseNameInvalid));
            });
        }

        private static bool HasInverseReference(
            NodeState node,
            NodeId referenceTypeId,
            NodeId targetId)
        {
            var references = new List<IReference>();
            node.GetReferences(new SystemContext(telemetry: null!), references);
            foreach (IReference reference in references)
            {
                if (reference.IsInverse &&
                    reference.ReferenceTypeId == referenceTypeId &&
                    reference.TargetId == targetId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// A hand-written fluent manager whose <c>BuildAsync</c> runs the
        /// activation: Configure, register authored nodes, publish references,
        /// seal.
        /// </summary>
        private sealed class AuthoringTestManager : FluentNodeManagerBase
        {
            public AuthoringTestManager(Action<INodeManagerBuilder> configure)
                : base(CreateMockServer().AsNodeProviderContext(), kNamespaceUri)
            {
                m_configure = configure;
            }

            public ushort TestNamespaceIndex => NamespaceIndexes[0];

            public ISystemContext TestSystemContext => SystemContext;

            public int PredefinedNodeCount => PredefinedNodes.Count;

            public async Task BuildAsync()
            {
                // the activation runs Configure, registers the authored nodes,
                // publishes references and seals.
                await CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            }

            protected override ValueTask ConfigureAsync(
                INodeManagerBuilder builder,
                CancellationToken cancellationToken)
            {
                m_builder = (NodeManagerBuilder)builder;
                m_configure(builder);
                return default;
            }

            public ValueTask RegisterAgainAsync()
            {
                return RegisterBuilderAsync(m_builder!, CancellationToken.None);
            }

            public NodeManagerBuilder CreateBuilder()
            {
                m_builder = CreateFluentBuilder(TestNamespaceIndex);
                return m_builder;
            }

            public void SeedTypeHierarchyNode(NodeId nodeId)
            {
                PredefinedNodes[nodeId] = new BaseDataVariableState(null)
                {
                    NodeId = nodeId,
                    BrowseName = new QualifiedName("Declaration", nodeId.NamespaceIndex),
                    IsPartOfTypeHierarchy = true
                };
            }

            public ValueTask RegisterAsync(NodeManagerBuilder builder)
            {
                return RegisterBuilderAsync(builder, CancellationToken.None);
            }

            private ValueTask RegisterBuilderAsync(NodeManagerBuilder builder, CancellationToken cancellationToken)
            {
                return builder.RegisterAuthoredNodesAsync(RegisterRootAsync, cancellationToken);
            }

            private async ValueTask RegisterRootAsync(NodeState node, CancellationToken cancellationToken)
            {
                await RegisterSubtreeAsync(SystemContext, node, PredefinedNodeRegistration.TopLevel, cancellationToken)
                    .ConfigureAwait(false);
            }

            public void SeedPredefinedNode(NodeId nodeId)
            {
                PredefinedNodes[nodeId] = new BaseObjectState(null)
                {
                    NodeId = nodeId,
                    BrowseName = new QualifiedName("Seeded", nodeId.NamespaceIndex)
                };
            }

            public void UseNullNodeIdFactory()
            {
                SystemContext.NodeIdFactory = new NullNodeIdFactory();
            }
            public bool ContainsPredefined(NodeId nodeId)
            {
                return PredefinedNodes.ContainsKey(nodeId);
            }

            public NodeState FindById(NodeId nodeId)
            {
                Assert.That(PredefinedNodes.TryGetValue(nodeId, out NodeState? node), Is.True);
                return node!;
            }

            public NodeState FindByBrowseName(string name)
            {
                foreach (NodeState node in PredefinedNodes.Values)
                {
                    if (node.BrowseName.Name == name)
                    {
                        return node;
                    }
                }
                Assert.Fail($"No predefined node named '{name}'.");
                return null!;
            }

            private static IServerInternal CreateMockServer()
            {
                var namespaceUris = new NamespaceTable();
                namespaceUris.Append(Ua.Namespaces.OpcUa);

                var telemetry = new Mock<ITelemetryContext>();
                telemetry
                    .SetupGet(context => context.LoggerFactory)
                    .Returns(NullLoggerFactory.Instance);

                var server = new Mock<IServerInternal>();
                server.SetupGet(value => value.NamespaceUris).Returns(namespaceUris);
                server.SetupGet(value => value.Telemetry).Returns(telemetry.Object);
                server.SetupGet(value => value.MessageContext)
                    .Returns(ServiceMessageContext.Create(telemetry.Object));
                server.SetupGet(value => value.DefaultSystemContext)
                    .Returns(new ServerSystemContext(server.Object));
                return server.Object;
            }

            private readonly Action<INodeManagerBuilder> m_configure;
            private NodeManagerBuilder? m_builder;
        }

        private sealed class CustomObjectState : BaseObjectState
        {
            public CustomObjectState(NodeState? parent)
                : base(parent)
            {
            }
        }
    }
}
