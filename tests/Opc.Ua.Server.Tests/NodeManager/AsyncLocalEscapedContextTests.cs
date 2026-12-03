// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.NodeManager;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that captured work cannot retain ambient guards after the owning operation ends, and
    /// that the registration state formerly kept in ambient slots travels with the registration.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    public sealed class AsyncLocalEscapedContextTests
    {
        /// <summary>
        /// Children registered with the root carry a nested registration and only the root is announced.
        /// </summary>
        [Test]
        public async Task NestedRegistrationAnnouncesOnlyTheRootAsync()
        {
            await using ProbeNodeManager manager = CreateManager();
            BaseObjectState root = CreateObject(manager, "Root");
            BaseObjectState child = CreateChild(manager, root, "Child");
            ILocalAddressSpace addressSpace = ((ILocalAddressSpaceSource)manager).CreateLocalAddressSpace();
            var announced = new ConcurrentQueue<NodeState>();
            addressSpace.NodeAdded += announced.Enqueue;

            await manager.RegisterAsync(root).AsTask().WaitAsync(kDeadline).ConfigureAwait(false);

            Assert.That(announced, Is.EqualTo(new NodeState[] { root }));
            Assert.That(manager.Registrations, Is.EqualTo(new[]
            {
                (Node: (NodeState)root, IsNested: false, ReservedNodeId: NodeId.Null),
                (Node: (NodeState)child, IsNested: true, ReservedNodeId: NodeId.Null)
            }));
            Assert.That(addressSpace.TryGetNode(child.NodeId, out NodeState? indexedChild), Is.True);
            Assert.That(indexedChild, Is.SameAs(child));
        }

        /// <summary>
        /// A registration started from inside another one, for a node that is not one of its children,
        /// is a registration of its own and announces its node, whether or not it escapes the callback.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task IndependentRegistrationInsideCallbackAnnouncesItselfAsync(bool escaped)
        {
            await using ProbeNodeManager manager = CreateManager();
            await using var work = new CapturedWork<NodeId>();
            BaseObjectState root = CreateObject(manager, "Registered");
            BaseObjectState independent = CreateObject(manager, "Independent");
            ILocalAddressSpace addressSpace = ((ILocalAddressSpaceSource)manager).CreateLocalAddressSpace();
            int rootNotifications = 0;
            int independentNotifications = 0;
            addressSpace.NodeAdded += node =>
            {
                if (ReferenceEquals(node, root))
                {
                    Interlocked.Increment(ref rootNotifications);
                }
                if (ReferenceEquals(node, independent))
                {
                    Interlocked.Increment(ref independentNotifications);
                }
            };
            manager.RegistrationProbe = _ => work.StartAsync(async () =>
            {
                await manager.RegisterAsync(independent).ConfigureAwait(false);
                return independent.NodeId;
            }, escaped);

            await manager.RegisterAsync(root).AsTask()
                .WaitAsync(kDeadline).ConfigureAwait(false);
            Assert.That(Volatile.Read(ref rootNotifications), Is.EqualTo(1));
            Assert.That(Volatile.Read(ref independentNotifications), Is.EqualTo(escaped ? 0 : 1));
            work.Release();
            NodeId registered = await work.Result.WaitAsync(kDeadline).ConfigureAwait(false);

            Assert.That(registered, Is.EqualTo(independent.NodeId));
            Assert.That(addressSpace.TryGetNode(independent.NodeId, out NodeState? indexed), Is.True);
            Assert.That(indexed, Is.SameAs(independent));
            Assert.That(Volatile.Read(ref rootNotifications), Is.EqualTo(1));
            Assert.That(Volatile.Read(ref independentNotifications), Is.EqualTo(1));
            Assert.That(
                manager.Registrations.Where(entry => ReferenceEquals(entry.Node, independent))
                    .Select(entry => entry.IsNested),
                Is.EqualTo(s_topLevelOnly));
        }

        /// <summary>
        /// The AddNodes reservation travels with the registration: indexing the reserved subtree does not
        /// replace a node that took the reserved identifier, and the registration names the reservation.
        /// </summary>
        [Test]
        public async Task AddNodesReservationTravelsWithTheRegistrationAsync()
        {
            await using ProbeNodeManager manager = CreateManager();
            BaseObjectState parent = CreateObject(manager, "Parent");
            await manager.RegisterAsync(parent).ConfigureAwait(false);
            var requested = new NodeId("Requested", manager.NamespaceIndexes[0]);
            var intruder = new BaseObjectState(null)
            {
                NodeId = requested,
                BrowseName = new QualifiedName("Intruder", manager.NamespaceIndexes[0])
            };
            manager.RegistrationProbe = node =>
            {
                Assert.That(node.NodeId, Is.EqualTo(requested));
                manager.Index(intruder);
                return default;
            };

            (ServiceResult result, NodeId added) = await manager.AddNodeAsync(
                CreateAddNodesContext(), CreateAddNodesItem(manager, parent, requested, "Requested"))
                .AsTask().WaitAsync(kDeadline).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNodeIdExists));
            Assert.That(added.IsNull, Is.True);
            ILocalAddressSpace addressSpace = ((ILocalAddressSpaceSource)manager).CreateLocalAddressSpace();
            Assert.That(addressSpace.TryGetNode(requested, out NodeState? indexed), Is.True);
            Assert.That(indexed, Is.SameAs(intruder), "The reserved subtree must not replace another node.");
            Assert.That(
                manager.Registrations.Where(entry => entry.Node.NodeId == requested)
                    .Select(entry => (entry.IsNested, entry.ReservedNodeId)),
                Is.EqualTo(new[] { (false, requested) }));
        }

        /// <summary>
        /// A registration started from inside the AddNodes pipeline is a registration of its own and does
        /// not inherit the reservation, whether or not it escapes the callback.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task RegistrationInsideAddNodesHasNoReservationAsync(bool escaped)
        {
            await using ProbeNodeManager manager = CreateManager();
            await using var work = new CapturedWork<StatusCode>();
            BaseObjectState parent = CreateObject(manager, "Parent");
            await manager.RegisterAsync(parent).ConfigureAwait(false);
            var requested = new NodeId("Requested", manager.NamespaceIndexes[0]);
            NodeState? candidate = null;
            manager.RegistrationProbe = async node =>
            {
                candidate = node;
                Assert.That(node.NodeId, Is.EqualTo(requested));
                manager.Index(node);
                try
                {
                    await work.StartAsync(async () =>
                    {
                        try
                        {
                            await manager.RegisterAsync(node).ConfigureAwait(false);
                            return StatusCodes.Good;
                        }
                        catch (ServiceResultException failure)
                        {
                            return failure.StatusCode;
                        }
                    }, escaped).ConfigureAwait(false);
                }
                finally
                {
                    manager.Unindex(node);
                }
            };

            (ServiceResult result, NodeId added) = await manager.AddNodeAsync(
                CreateAddNodesContext(), CreateAddNodesItem(manager, parent, requested, "Requested"))
                .AsTask().WaitAsync(kDeadline).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, $"AddNodes failed: {result}");
            Assert.That(added, Is.EqualTo(requested));
            Assert.That(candidate, Is.Not.Null);
            work.Release();
            StatusCode observed = await work.Result.WaitAsync(kDeadline).ConfigureAwait(false);

            Assert.That(observed, Is.EqualTo((StatusCode)StatusCodes.Good));
            ILocalAddressSpace addressSpace = ((ILocalAddressSpaceSource)manager).CreateLocalAddressSpace();
            Assert.That(addressSpace.TryGetNode(requested, out NodeState? indexed), Is.True);
            Assert.That(indexed, Is.SameAs(candidate));
            Assert.That(indexed!.NodeId, Is.EqualTo(requested));
        }

        /// <summary>
        /// An operation the local address space drives is announced once, by the address space, for the
        /// root of the subtree, while the same change made directly on the node manager announces itself.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        [TestCase("add")]
        [TestCase("range")]
        [TestCase("remove")]
        [TestCase("direct-add")]
        [TestCase("direct-remove")]
        public async Task AddressSpaceOperationIsAnnouncedOnceAsync(string operation)
        {
            await using ProbeNodeManager manager = CreateManager();
            BaseObjectState root = CreateObject(manager, "Operation");
            BaseObjectState child = CreateChild(manager, root, "OperationChild");
            ILocalAddressSpace addressSpace = ((ILocalAddressSpaceSource)manager).CreateLocalAddressSpace();
            if (operation is "remove" or "direct-remove")
            {
                await manager.RegisterAsync(root).AsTask().WaitAsync(kDeadline).ConfigureAwait(false);
            }
            var added = new ConcurrentQueue<NodeState>();
            var removed = new ConcurrentQueue<NodeId>();
            addressSpace.NodeAdded += added.Enqueue;
            addressSpace.NodeRemoved += removed.Enqueue;

            switch (operation)
            {
                case "add":
                    await addressSpace.AddOrUpdateNodeAsync(root).AsTask()
                        .WaitAsync(kDeadline).ConfigureAwait(false);
                    Assert.That(added, Is.EqualTo(new NodeState[] { root }));
                    Assert.That(removed, Is.Empty);
                    break;
                case "range":
                    await addressSpace.AddOrUpdateRangeAsync([root]).AsTask()
                        .WaitAsync(kDeadline).ConfigureAwait(false);
                    Assert.That(added, Is.Empty);
                    Assert.That(removed, Is.Empty);
                    break;
                case "remove":
                    Assert.That(await addressSpace.RemoveNodeAsync(root.NodeId).AsTask()
                        .WaitAsync(kDeadline).ConfigureAwait(false), Is.True);
                    Assert.That(added, Is.Empty);
                    Assert.That(removed, Is.EqualTo(new[] { root.NodeId }));
                    break;
                case "direct-add":
                    await manager.RegisterAsync(root).AsTask().WaitAsync(kDeadline).ConfigureAwait(false);
                    Assert.That(added, Is.EqualTo(new NodeState[] { root }));
                    Assert.That(removed, Is.Empty);
                    break;
                case "direct-remove":
                    Assert.That(await manager.DeleteNodeAsync(manager.SystemContext, root.NodeId).AsTask()
                        .WaitAsync(kDeadline).ConfigureAwait(false), Is.True);
                    Assert.That(added, Is.Empty);
                    Assert.That(removed, Is.EquivalentTo(new[] { root.NodeId, child.NodeId }));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
            Assert.That(addressSpace.TryGetNode(child.NodeId, out _), Is.EqualTo(!operation.EndsWith(
                "remove", StringComparison.Ordinal)));
        }

        /// <summary>
        /// Calling the obsolete overload starts a top-level registration through the registration overload.
        /// </summary>
        [Test]
        public async Task ObsoleteOverloadStartsTopLevelRegistrationAsync()
        {
            await using ProbeNodeManager manager = CreateManager();
            BaseObjectState root = CreateObject(manager, "ObsoleteRoot");
            BaseObjectState child = CreateChild(manager, root, "ObsoleteChild");
            ILocalAddressSpace addressSpace = ((ILocalAddressSpaceSource)manager).CreateLocalAddressSpace();
            var announced = new ConcurrentQueue<NodeState>();
            addressSpace.NodeAdded += announced.Enqueue;

            await manager.RegisterThroughObsoleteOverloadAsync(root).AsTask()
                .WaitAsync(kDeadline).ConfigureAwait(false);

            Assert.That(announced, Is.EqualTo(new NodeState[] { root }));
            Assert.That(manager.Registrations.Select(entry => (entry.Node, entry.IsNested)), Is.EqualTo(new[]
            {
                ((NodeState)root, false),
                ((NodeState)child, true)
            }));
        }

        /// <summary>
        /// A node manager that still overrides the obsolete overload keeps working on every registration
        /// path; its override runs once for every node, only the registration guarantees are reduced.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        [TestCase("top-level")]
        [TestCase("address-space")]
        [TestCase("add-nodes")]
        public async Task ObsoleteOverrideStillRegistersNodesAsync(string path)
        {
            await using LegacyOverrideNodeManager manager = CreateLegacyManager();
            BaseObjectState parent = CreateObject(manager, "LegacyParent");
            BaseObjectState child = CreateChild(manager, parent, "LegacyChild");
            ILocalAddressSpace addressSpace = ((ILocalAddressSpaceSource)manager).CreateLocalAddressSpace();
            var announced = new ConcurrentQueue<NodeState>();
            addressSpace.NodeAdded += announced.Enqueue;

            switch (path)
            {
                case "top-level":
                    await manager.AddPredefinedNodeAsync(parent).AsTask().WaitAsync(kDeadline).ConfigureAwait(false);
                    break;
                case "address-space":
                    await addressSpace.AddOrUpdateNodeAsync(parent).AsTask()
                        .WaitAsync(kDeadline).ConfigureAwait(false);
                    break;
                case "add-nodes":
                    await manager.AddPredefinedNodeAsync(parent).AsTask().WaitAsync(kDeadline).ConfigureAwait(false);
                    var requested = new NodeId("LegacyRequested", manager.NamespaceIndexes[0]);
                    (ServiceResult result, NodeId added) = await manager.AddNodeAsync(
                        CreateAddNodesContext(), CreateAddNodesItem(manager, parent, requested, "Requested"))
                        .AsTask().WaitAsync(kDeadline).ConfigureAwait(false);
                    Assert.That(ServiceResult.IsGood(result), Is.True, $"AddNodes failed: {result}");
                    Assert.That(added, Is.EqualTo(requested));
                    Assert.That(addressSpace.TryGetNode(requested, out NodeState? created), Is.True);
                    Assert.That(manager.Overridden, Does.Contain(created));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(path));
            }

            Assert.That(manager.Overridden.Count(node => ReferenceEquals(node, parent)), Is.EqualTo(1));
            Assert.That(manager.Overridden.Count(node => ReferenceEquals(node, child)), Is.EqualTo(1));
            Assert.That(addressSpace.TryGetNode(parent.NodeId, out NodeState? indexedParent), Is.True);
            Assert.That(indexedParent, Is.SameAs(parent));
            Assert.That(addressSpace.TryGetNode(child.NodeId, out NodeState? indexedChild), Is.True);
            Assert.That(indexedChild, Is.SameAs(child));
            Assert.That(announced, Does.Contain(parent));
        }
        /// <summary>
        /// An external write in escaped work must not inherit the framework-bump notification suppression.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FrameworkBumpSuppressionExpiresAfterCallbackAsync(bool escaped)
        {
            await using var work = new CapturedWork<bool>();
            var context = new SystemContext(NUnitTelemetryContext.Create());
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId("Versioned", 2),
                BrowseName = new QualifiedName("Versioned", 2)
            };
            int notifications = 0;
            PropertyState<string> version = node.EnableModelChangeTracking(
                2, (_, _) => Interlocked.Increment(ref notifications));
            version.OnStateChangedAsync = async (_, _, _, _) =>
            {
                Assert.That(NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump, Is.True);
                await work.StartAsync(() =>
                {
                    bool inside = NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump;
                    var value = new Variant("42");
                    StatusCode status = StatusCodes.Good;
                    DateTimeUtc timestamp = DateTime.UtcNow;
                    ServiceResult result = version.OnWriteValue!(
                        context, version, NumericRange.Null, QualifiedName.Null,
                        ref value, ref status, ref timestamp);
                    Assert.That(ServiceResult.IsGood(result), Is.True);
                    return new ValueTask<bool>(inside);
                }, escaped).ConfigureAwait(false);
            };

            await Task.Run(() => node.BumpNodeVersion(context)).WaitAsync(kDeadline).ConfigureAwait(false);
            Assert.That(NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump, Is.False);
            work.Release();
            bool observed = await work.Result.WaitAsync(kDeadline).ConfigureAwait(false);

            Assert.That(observed, Is.EqualTo(!escaped));
            Assert.That(Volatile.Read(ref notifications), Is.EqualTo(escaped ? 1 : 0));
            Assert.That(version.Value, Is.EqualTo("42"));
        }

        /// <summary>
        /// Captured nested work falls back only to enclosing scopes that are still active.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task EndedInnerScopeUsesOnlyAnActiveParentAsync(bool keepParent)
        {
            var current = new AsyncLocal<NodeManagerAmbientScope<int>?>();
            using var parent = new NodeManagerAmbientScope<int>(current, 1);
            await using var work = new CapturedWork<int>();
            using (new NodeManagerAmbientScope<int>(current, 2))
            {
                await work.StartAsync(
                    () => new ValueTask<int>(NodeManagerAmbientScope<int>.GetValue(current)),
                    escaped: true).ConfigureAwait(false);
            }
            if (!keepParent)
            {
                parent.Dispose();
            }
            work.Release();

            Assert.That(await work.Result.WaitAsync(kDeadline).ConfigureAwait(false),
                Is.EqualTo(keepParent ? 1 : 0));
            Assert.That(NodeManagerAmbientScope<int>.GetValue(current), Is.EqualTo(keepParent ? 1 : 0));
        }

        /// <summary>
        /// A captured child cannot use readiness after its own initializer ends.
        /// </summary>
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public async Task ReadinessScopeUsesOnlyActiveInitializerAncestorsAsync(int scopeState)
        {
            IServerInternal parentServer = Mock.Of<IServerInternal>();
            IServerInternal innerServer = Mock.Of<IServerInternal>();
            NodeManagerGeneration parentGeneration = NodeManagerGenerationRegistry.Of(parentServer).GetOrCreate(
                Mock.Of<IAsyncNodeManager>());
            NodeManagerGeneration innerGeneration = NodeManagerGenerationRegistry.Of(innerServer).GetOrCreate(
                Mock.Of<IAsyncNodeManager>());
            using var parent = new NodeManagerReadinessScope(parentServer, parentGeneration);
            await using var work = new CapturedWork<(
                bool ParentGeneration, bool InnerGeneration, bool ParentServer, bool InnerServer)>();
            using (var inner = new NodeManagerReadinessScope(innerServer, innerGeneration, parent))
            {
                await work.StartAsync(() => new((
                    inner.Includes(parentGeneration),
                    inner.Includes(innerGeneration),
                    inner.Includes(parentServer),
                    inner.Includes(innerServer))), escaped: scopeState != 0).ConfigureAwait(false);
            }
            Assert.That(parent.Includes(parentGeneration), Is.True);
            Assert.That(parent.Includes(innerGeneration), Is.False);
            if (scopeState == 2)
            {
                parent.Dispose();
            }
            work.Release();
            (bool ParentGeneration, bool InnerGeneration, bool ParentServer, bool InnerServer) observed =
                await work.Result.WaitAsync(kDeadline).ConfigureAwait(false);
            Assert.That(observed.ParentGeneration, Is.EqualTo(scopeState == 0));
            Assert.That(observed.InnerGeneration, Is.EqualTo(scopeState == 0));
            Assert.That(observed.ParentServer, Is.EqualTo(scopeState == 0));
            Assert.That(observed.InnerServer, Is.EqualTo(scopeState == 0));
            parent.Dispose();
            Assert.That(parent.Includes(parentGeneration), Is.False);
            Assert.That(parent.Includes(parentServer), Is.False);
        }

        /// <summary>
        /// Failure revokes a captured guard as well as restoring the caller's slot.
        /// </summary>
        [Test]
        public async Task FailedOperationRevokesCapturedScopeAsync()
        {
            var current = new AsyncLocal<NodeManagerAmbientScope<int>?>();
            await using var work = new CapturedWork<int>();
            var expected = new InvalidOperationException("The owning callback failed.");
            InvalidOperationException? observed = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var scope = new NodeManagerAmbientScope<int>(current, 1);
                await work.StartAsync(
                    () => new ValueTask<int>(NodeManagerAmbientScope<int>.GetValue(current)),
                    escaped: true).ConfigureAwait(false);
                throw expected;
            }).ConfigureAwait(false);
            Assert.That(observed, Is.SameAs(expected));
            Assert.That(NodeManagerAmbientScope<int>.GetValue(current), Is.Zero);
            work.Release();
            Assert.That(await work.Result.WaitAsync(kDeadline).ConfigureAwait(false), Is.Zero);
        }

        /// <summary>
        /// Ending one flow does not revoke a separate flow that uses the same ambient slot.
        /// </summary>
        [Test]
        public async Task IndependentScopesRemainActiveUntilTheirOwnExitAsync()
        {
            var current = new AsyncLocal<NodeManagerAmbientScope<int>?>();
            var secondActive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> first = Task.Run(async () =>
            {
                try
                {
                    using var scope = new NodeManagerAmbientScope<int>(current, 1);
                    await secondActive.Task.WaitAsync(kDeadline).ConfigureAwait(false);
                    Assert.That(NodeManagerAmbientScope<int>.GetValue(current), Is.EqualTo(1));
                }
                finally
                {
                    firstEnded.TrySetResult(true);
                }
                return NodeManagerAmbientScope<int>.GetValue(current);
            });
            Task<int> second = Task.Run(async () =>
            {
                using var scope = new NodeManagerAmbientScope<int>(current, 2);
                secondActive.TrySetResult(true);
                await firstEnded.Task.WaitAsync(kDeadline).ConfigureAwait(false);
                return NodeManagerAmbientScope<int>.GetValue(current);
            });
            int[] values = await Task.WhenAll(first, second).ConfigureAwait(false);

            Assert.That(values, Is.EqualTo(s_siblingScopeValues));
            Assert.That(NodeManagerAmbientScope<int>.GetValue(current), Is.Zero);
        }

        /// <summary>
        /// Creates a socket-free manager using the neighboring node-management fixture's mock setup.
        /// </summary>
        private static ProbeNodeManager CreateManager()
        {
            IServerInternal server = CreateServer(out MonitoredItemQueueFactory queues);
            return new ProbeNodeManager(server, queues);
        }

        /// <summary>
        /// Creates a socket-free manager that overrides the obsolete registration overload.
        /// </summary>
        private static LegacyOverrideNodeManager CreateLegacyManager()
        {
            IServerInternal server = CreateServer(out MonitoredItemQueueFactory queues);
            return new LegacyOverrideNodeManager(server, queues);
        }

        /// <summary>
        /// Creates the mocked server both managers run against.
        /// </summary>
        private static IServerInternal CreateServer(out MonitoredItemQueueFactory queues)
        {
            var server = new Mock<IServerInternal>();
            var master = new Mock<IMasterNodeManager>();
            var configurationManager = new Mock<IConfigurationNodeManager>();
            var namespaces = new NamespaceTable();
            namespaces.Append("urn:opcfoundation.org:Tests:F12");
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            queues = new MonitoredItemQueueFactory(telemetry);
            server.Setup(value => value.NamespaceUris).Returns(namespaces);
            server.Setup(value => value.ServerUris).Returns(new StringTable());
            server.Setup(value => value.TypeTree).Returns(new TypeTable(namespaces));
            server.Setup(value => value.Factory).Returns(EncodeableFactory.Create());
            server.Setup(value => value.Telemetry).Returns(telemetry);
            server.Setup(value => value.NodeManager).Returns(master.Object);
            server.Setup(value => value.MonitoredItemQueueFactory).Returns(queues);
            master.Setup(value => value.ConfigurationNodeManager).Returns(configurationManager.Object);
            server.Setup(value => value.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            return server.Object;
        }

        /// <summary>
        /// Creates a node with a fixed nonstandard namespace identifier.
        /// </summary>
        private static BaseObjectState CreateObject(AsyncCustomNodeManager manager, string name)
        {
            return new BaseObjectState(null)
            {
                NodeId = new NodeId(name, manager.NamespaceIndexes[0]),
                BrowseName = new QualifiedName(name, manager.NamespaceIndexes[0])
            };
        }

        /// <summary>
        /// Creates a component child of <paramref name="parent"/> with a fixed identifier.
        /// </summary>
        private static BaseObjectState CreateChild(AsyncCustomNodeManager manager, BaseObjectState parent, string name)
        {
            BaseObjectState child = CreateObject(manager, name);
            child.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            parent.AddChild(child);
            return child;
        }

        /// <summary>
        /// Creates the operation context of an AddNodes request.
        /// </summary>
        private static OperationContext CreateAddNodesContext()
        {
            var session = new Mock<ISession>();
            session.Setup(value => value.EffectiveIdentity).Returns(new Mock<IUserIdentity>().Object);
            session.Setup(value => value.PreferredLocales).Returns([]);
            return new OperationContext(
                new RequestHeader(), null!, RequestType.AddNodes, RequestLifetime.None, session.Object);
        }

        /// <summary>
        /// Creates an AddNodes item for an object organized by <paramref name="parent"/>.
        /// </summary>
        private static AddNodesItem CreateAddNodesItem(
            AsyncCustomNodeManager manager,
            NodeState parent,
            NodeId requested,
            string browseName)
        {
            return new AddNodesItem
            {
                ParentNodeId = parent.NodeId,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                BrowseName = new QualifiedName(browseName, manager.NamespaceIndexes[0]),
                NodeClass = NodeClass.Object,
                TypeDefinition = ObjectTypeIds.BaseObjectType,
                RequestedNewNodeId = requested
            };
        }

        /// <summary>
        /// Captures a real child task and positively holds it until either in-scope or post-return release.
        /// </summary>
        /// <typeparam name="T">The observation produced by the captured child task.</typeparam>
        private sealed class CapturedWork<T> : IAsyncDisposable
        {
            /// <summary>
            /// Gets the observation task after the callback has started it.
            /// </summary>
            /// <exception cref="InvalidOperationException"></exception>
            public Task<T> Result => m_worker ??
                throw new InvalidOperationException("The production callback did not start the child task.");

            /// <summary>
            /// Starts the child inside the production scope and optionally awaits it inside that same scope.
            /// </summary>
            /// <exception cref="InvalidOperationException"></exception>
            public async ValueTask StartAsync(Func<ValueTask<T>> observe, bool escaped)
            {
                if (m_worker is not null)
                {
                    throw new InvalidOperationException("The probe callback ran more than once.");
                }
                m_worker = Task.Run(async () =>
                {
                    m_entered.TrySetResult(true);
                    await m_release.Task.ConfigureAwait(false);
                    return await observe().ConfigureAwait(false);
                });
                await m_entered.Task.WaitAsync(kDeadline).ConfigureAwait(false);
                if (!escaped)
                {
                    Release();
                    await m_worker.WaitAsync(kDeadline).ConfigureAwait(false);
                }
            }

            /// <summary>
            /// Allows the captured task to observe its context.
            /// </summary>
            public void Release()
            {
                m_release.TrySetResult(true);
            }

            /// <inheritdoc/>
            public async ValueTask DisposeAsync()
            {
                Release();
                if (m_worker is not null)
                {
                    await m_worker.WaitAsync(kDeadline).ConfigureAwait(false);
                }
            }

            /// <summary>The observation worker, joined before the owner is disposed.</summary>
            private Task<T>? m_worker;

            /// <summary>Positive evidence that the child started inside the callback.</summary>
            private readonly TaskCompletionSource<bool> m_entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>The explicit observation release, not an elapsed-time signal.</summary>
            private readonly TaskCompletionSource<bool> m_release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// Test-only subclass exposing existing registration callbacks and its own mock queue ownership.
        /// </summary>
        private sealed class ProbeNodeManager : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates the probe manager.
            /// </summary>
            public ProbeNodeManager(IServerInternal server, MonitoredItemQueueFactory queues)
                : base(server, new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration()
                }, new Mock<ILogger>().Object, "urn:opcfoundation.org:Tests:F12")
            {
                m_queues = queues;
            }

            /// <summary>
            /// Gets or sets the next registration callback.
            /// </summary>
            public Func<NodeState, ValueTask>? RegistrationProbe { get; set; }

            /// <inheritdoc/>
            public override bool AllowNodeManagement => true;

            /// <summary>
            /// Gets every registration the framework made, in order.
            /// </summary>
            public ConcurrentQueue<(NodeState Node, bool IsNested, NodeId ReservedNodeId)> Registrations { get; } = new();

            /// <summary>
            /// Starts a top-level asynchronous registration.
            /// </summary>
            public ValueTask RegisterAsync(NodeState node)
            {
                return AddPredefinedNodeAsync(SystemContext, node, PredefinedNodeRegistration.TopLevel);
            }

            /// <summary>
            /// Starts a registration through the obsolete overload.
            /// </summary>
            public ValueTask RegisterThroughObsoleteOverloadAsync(NodeState node)
            {
#pragma warning disable CS0618 // Type or member is obsolete
                return AddPredefinedNodeAsync(SystemContext, node);
#pragma warning restore CS0618 // Type or member is obsolete
            }

            /// <summary>
            /// Seeds the adapter's dictionary inside its supplied add delegate.
            /// </summary>
            public void Index(NodeState node)
            {
                PredefinedNodes.AddOrUpdate(node.NodeId, node, (_, _) => node);
            }

            /// <summary>
            /// Removes the exact temporary collision seed before the outer AddNodes pipeline indexes it.
            /// </summary>
            public void Unindex(NodeState node)
            {
                Assert.That(PredefinedNodes.TryGetValue(node.NodeId, out NodeState? indexed), Is.True);
                Assert.That(indexed, Is.SameAs(node));
                Assert.That(PredefinedNodes.TryRemove(node.NodeId, out _), Is.True);
            }

            /// <summary>
            /// Creates an adapter using this manager's actual predefined dictionary type.
            /// </summary>
            public PredefinedNodesAddressSpace CreateProbeAddressSpace(
                Func<NodeState, CancellationToken, ValueTask> add,
                Func<NodeId, CancellationToken, ValueTask<bool>> remove)
            {
                return new PredefinedNodesAddressSpace(SystemContext, PredefinedNodes, add, remove);
            }

            /// <inheritdoc/>
            public override async ValueTask DisposeAsync()
            {
                await base.DisposeAsync().ConfigureAwait(false);
                m_queues.Dispose();
            }

            /// <inheritdoc/>
            protected override ValueTask AddPredefinedNodeAsync(
                ISystemContext context,
                NodeState node,
                PredefinedNodeRegistration registration,
                CancellationToken cancellationToken = default)
            {
                Registrations.Enqueue((node, registration.IsNested, registration.ReservedNodeId));
                return base.AddPredefinedNodeAsync(context, node, registration, cancellationToken);
            }

            /// <inheritdoc/>
            protected override async ValueTask<NodeState> AddBehaviourToPredefinedNodeAsync(
                ISystemContext context,
                NodeState predefinedNode,
                CancellationToken cancellationToken = default)
            {
                Func<NodeState, ValueTask>? probe = RegistrationProbe;
                RegistrationProbe = null;
                if (probe is not null)
                {
                    await probe(predefinedNode).ConfigureAwait(false);
                }
                return predefinedNode;
            }

            /// <summary>The test-owned queue factory.</summary>
            private readonly MonitoredItemQueueFactory m_queues;
        }

        /// <summary>
        /// A node manager written against the obsolete registration overload.
        /// </summary>
        private sealed class LegacyOverrideNodeManager : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates the manager.
            /// </summary>
            public LegacyOverrideNodeManager(IServerInternal server, MonitoredItemQueueFactory queues)
                : base(server, new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration()
                }, new Mock<ILogger>().Object, "urn:opcfoundation.org:Tests:F12")
            {
                m_queues = queues;
            }

            /// <summary>
            /// Gets every node the obsolete override saw, in order.
            /// </summary>
            public ConcurrentQueue<NodeState> Overridden { get; } = new();

            /// <inheritdoc/>
            public override bool AllowNodeManagement => true;

            /// <inheritdoc/>
            public override async ValueTask DisposeAsync()
            {
                await base.DisposeAsync().ConfigureAwait(false);
                m_queues.Dispose();
            }

            /// <inheritdoc/>
            [Obsolete("Exercises the obsolete overload.")]
            protected override ValueTask AddPredefinedNodeAsync(
                ISystemContext context,
                NodeState node,
                CancellationToken cancellationToken = default)
            {
                Overridden.Enqueue(node);
                return base.AddPredefinedNodeAsync(context, node, cancellationToken);
            }

            /// <summary>The test-owned queue factory.</summary>
            private readonly MonitoredItemQueueFactory m_queues;
        }

        /// <summary>The failure deadline, never used as evidence of scope expiration.</summary>
        private static readonly TimeSpan kDeadline = TimeSpan.FromSeconds(30);

        /// <summary>The values observed by the sibling whose frame expired and the still-active sibling.</summary>
        private static readonly int[] s_siblingScopeValues = [0, 2];

        /// <summary>The nesting of a single top-level registration.</summary>
        private static readonly bool[] s_topLevelOnly = [false];
    }
}
