// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Tests;
using Opc.Ua.Robotics.Server;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.Di.Tests
{
    /// <summary>
    /// Exercises the sample's real callback wiring without a listening server or sample animation loops.
    /// </summary>
    [TestFixture]
    [Category("DI")]
    public sealed class RobotCellAuthorizationRegressionTests
    {
        /// <summary>
        /// An anonymous write on the second robot must not reach the protected first robot's callback.
        /// </summary>
        [Test]
        [Category("SecurityRegression")]
        public async Task SecurityF22R2CannotMutateProtectedR1Async()
        {
            await using Harness harness = await Harness.CreateAsync().ConfigureAwait(false);

            ServiceResult secondRobot = await WriteAsync(harness.R2, harness.Anonymous, 25).ConfigureAwait(false);
            Assert.That(secondRobot.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            Assert.That(ReadDouble(harness.R1), Is.EqualTo(100));
            Assert.That(ReadDouble(harness.R2), Is.EqualTo(100));

            ServiceResult protectedRobot = await WriteAsync(harness.R1, harness.Anonymous, 25).ConfigureAwait(false);
            Assert.That(protectedRobot.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(ReadDouble(harness.R1), Is.EqualTo(100));

            ServiceResult owner = await WriteAsync(harness.R1, harness.Operator, 25).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(owner), Is.True, owner.ToString());
            Assert.That(ReadDouble(harness.R1), Is.EqualTo(25));
            Assert.That(ReadDouble(harness.R2), Is.EqualTo(100), "R1 is the only speed-override command target");
        }

        /// <summary>
        /// The authorized command target still accepts both endpoints of the supported speed range.
        /// </summary>
        [TestCase(0.0)]
        [TestCase(100.0)]
        [Category("SecurityRegression")]
        public async Task SecurityF22AuthorizedR1KeepsItsOwnSpeedTargetAsync(double value)
        {
            await using Harness harness = await Harness.CreateAsync().ConfigureAwait(false);

            ServiceResult result = await WriteAsync(harness.R1, harness.Operator, value).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(ReadDouble(harness.R1), Is.EqualTo(value));
            Assert.That(ReadDouble(harness.R2), Is.EqualTo(100));
            ServiceResult secondRobot = await WriteAsync(harness.R2, harness.Operator, 25).ConfigureAwait(false);
            Assert.That(secondRobot.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            Assert.That(ReadDouble(harness.R1), Is.EqualTo(value));
        }

        /// <summary>
        /// Isolating the callback must retain the builder's validation before any target is changed.
        /// </summary>
        [TestCase(-0.01)]
        [TestCase(100.01)]
        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [Category("SecurityRegression")]
        public async Task SecurityF22InvalidSpeedDoesNotChangeEitherRobotAsync(double value)
        {
            await using Harness harness = await Harness.CreateAsync().ConfigureAwait(false);

            ServiceResult result = await WriteAsync(harness.R1, harness.Operator, value).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(ReadDouble(harness.R1), Is.EqualTo(100));
            Assert.That(ReadDouble(harness.R2), Is.EqualTo(100));
        }

        /// <summary>
        /// Uses the same asynchronous Value-attribute entry point as the server's Write service.
        /// </summary>
        private static ValueTask<ServiceResult> WriteAsync(
            BaseVariableState variable,
            ISystemContext context,
            double value)
        {
            return variable.WriteAttributeAsync(context, Attributes.Value, default, new DataValue(Variant.From(value)));
        }

        /// <summary>
        /// Reads a speed value without boxing the Variant.
        /// </summary>
        private static double ReadDouble(BaseVariableState variable)
        {
            Assert.That(variable.WrappedValue.TryGetValue(out double value), Is.True);
            return value;
        }

        /// <summary>
        /// Hosts the actual Robotics model and RobotCell configuration on in-memory server services.
        /// </summary>
        private sealed class Harness : IAsyncDisposable
        {
            /// <summary>
            /// Creates a model owner and two distinct request contexts.
            /// </summary>
            private Harness()
            {
                m_telemetry = NUnitTelemetryContext.Create();
                var server = new Mock<IServerInternal>();
                var master = new Mock<IMasterNodeManager>();
                var namespaces = new NamespaceTable();
                namespaces.Append("urn:security:f22:server");
                m_queues = new MonitoredItemQueueFactory(m_telemetry);
                server.SetupGet(value => value.NamespaceUris).Returns(namespaces);
                server.SetupGet(value => value.ServerUris).Returns(new StringTable());
                server.SetupGet(value => value.TypeTree).Returns(new TypeTable(namespaces));
                server.SetupGet(value => value.Factory).Returns(EncodeableFactory.Create());
                server.SetupGet(value => value.Telemetry).Returns(m_telemetry);
                server.SetupGet(value => value.NodeManager).Returns(master.Object);
                server.SetupGet(value => value.SessionManager).Returns(Mock.Of<ISessionManager>());
                server.SetupGet(value => value.MonitoredItemQueueFactory).Returns(m_queues);
                server.SetupGet(value => value.NamespaceMetadata)
                    .Returns(Mock.Of<INamespaceMetadataService>());
                server.SetupGet(value => value.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
                master.Setup(value => value.GetManagerHandleAsync(
                        It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns((NodeId id, CancellationToken ct) => ResolveRegistryNodeAsync(id, ct));
                master.Setup(value => value.AddReferencesAsync(
                        It.IsAny<NodeId>(), It.IsAny<IList<IReference>>(), It.IsAny<CancellationToken>()))
                    .Returns((NodeId id, IList<IReference> references, CancellationToken ct) =>
                        m_registry!.AddReferencesAsync(new Dictionary<NodeId, IList<IReference>>
                        {
                            [id] = references
                        }, ct));

                m_configuration = new ApplicationConfiguration(m_telemetry)
                {
                    ApplicationUri = "urn:security:f22:server",
                    ServerConfiguration = new ServerConfiguration()
                };
                m_server = server.Object.AsNodeProviderContext();
                m_core = new BaseModelNodeManager(server.Object, m_configuration);
                m_manager = new RoboticsNodeManager(
                    m_server,
                    m_configuration,
                    [
                        new RoboticsModelProvider(),
                        new global::Robotics.OpenUsdModelProvider(),
                        new global::Robotics.RslModelProvider(),
                        new global::Robotics.GposModelProvider()
                    ],
                    new RoboticsServerOptions
                    {
                        InstanceNamespaceUri = "urn:security:f22:instances"
                    });
                Anonymous = m_manager.SystemContext.Copy();
                Anonymous.SessionId = new NodeId("anonymous", 1);
                Anonymous.UserIdentity = new UserIdentity();
                var identity = new Mock<IUserIdentity>();
                identity.SetupGet(value => value.TokenType).Returns(UserTokenType.UserName);
                identity.SetupGet(value => value.DisplayName).Returns("operator");
                identity.SetupGet(value => value.GrantedRoleIds)
                    .Returns([Ua.ObjectIds.WellKnownRole_AuthenticatedUser]);
                Operator = m_manager.SystemContext.Copy();
                Operator.SessionId = new NodeId("operator", 1);
                Operator.UserIdentity = identity.Object;
            }

            /// <summary>
            /// Gets the anonymous request context.
            /// </summary>
            public ServerSystemContext Anonymous { get; }

            /// <summary>
            /// Gets the authenticated request context.
            /// </summary>
            public ServerSystemContext Operator { get; }

            /// <summary>
            /// Gets R1's real command variable.
            /// </summary>
            public BaseVariableState R1 { get; private set; } = null!;

            /// <summary>
            /// Gets R2's real observation variable.
            /// </summary>
            public BaseVariableState R2 { get; private set; } = null!;

            /// <summary>
            /// Builds the real model and sample without starting a server or the animations.
            /// </summary>
            public static async ValueTask<Harness> CreateAsync()
            {
                var harness = new Harness();
                try
                {
                    await harness.m_core.ImportBaseModelAsync().ConfigureAwait(false);
                    harness.m_mount = await DiOpenUsdMounts.CreateRobotAsync().ConfigureAwait(false);
                    harness.m_registry = (XRegistryRegistrationNodeManager)await harness.m_mount.CreateAsync(
                        harness.m_server, harness.m_configuration, CancellationToken.None).ConfigureAwait(false);
                    await harness.m_registry.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                        .ConfigureAwait(false);
                    harness.m_cell = new global::Robotics.RobotCell(
                        harness.m_telemetry.CreateLogger<global::Robotics.RobotCell>(),
                        new global::Robotics.CellChoreographer(faultProbability: 0),
                        harness.m_mount);
                    await harness.m_manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                        .ConfigureAwait(false);
                    IRoboticsBuildContext context = harness.m_manager.CreateRoboticsBuildContext();
                    bool materialised = await harness.m_cell.ConfigureAddressSpaceAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    Assert.That(materialised, Is.True, "the real sample cell must have been built successfully");
                    NodeState cell = harness.Child(context.DeviceSet, "RobotCell");
                    NodeState devices = harness.Child(cell, "MotionDevices");
                    harness.R1 = harness.SpeedOverride(harness.Child(devices, "R1"));
                    harness.R2 = harness.SpeedOverride(harness.Child(devices, "R2"));
                    return harness;
                }
                catch
                {
                    await harness.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            /// <inheritdoc/>
            public async ValueTask DisposeAsync()
            {
                m_cell?.Dispose();
                try
                {
                    await m_manager.DisposeAsync().ConfigureAwait(false);
                    if (m_registry is not null)
                    {
                        await m_registry.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    try
                    {
                        await m_core.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        m_queues.Dispose();
                        if (m_mount is not null)
                        {
                            await m_mount.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                }
            }

            /// <summary>
            /// Routes references to their actual mounted owner in the in-memory fixture.
            /// </summary>
            private async ValueTask<(NodeHandle? Handle, IAsyncNodeManager? Owner)> ResolveRegistryNodeAsync(
                NodeId id, CancellationToken ct)
            {
                if (m_registry is { } registry &&
                    await registry.GetManagerHandleAsync(id, ct)
                        .ConfigureAwait(false) is { } handle)
                {
                    return (handle, registry);
                }
                return (null, null);
            }

            /// <summary>
            /// Finds the actual variable under a robot's ParameterSet.
            /// </summary>
            private BaseVariableState SpeedOverride(NodeState robot)
            {
                return (BaseVariableState)Child(Child(robot, "ParameterSet"), "SpeedOverride");
            }

            /// <summary>
            /// Resolves a materialised child without depending on model namespace indices.
            /// </summary>
            /// <exception cref="InvalidOperationException">
            /// The requested child is absent from the materialised parent.
            /// </exception>
            private BaseInstanceState Child(NodeState parent, string browseName)
            {
                var children = new List<BaseInstanceState>();
                parent.GetChildren(m_manager.SystemContext, children);
                foreach (BaseInstanceState child in children)
                {
                    if (string.Equals(child.BrowseName.Name, browseName, StringComparison.Ordinal))
                    {
                        return child;
                    }
                }
                throw new InvalidOperationException($"Missing {parent.BrowseName}/{browseName}.");
            }

            /// <summary>
            /// The real address-space owner.
            /// </summary>
            private readonly RoboticsNodeManager m_manager;

            /// <summary>
            /// The offline owner of the real OPC UA base model.
            /// </summary>
            private readonly BaseModelNodeManager m_core;

            /// <summary>
            /// The real sample configurator.
            /// </summary>
            private global::Robotics.RobotCell? m_cell;

            private readonly ITelemetryContext m_telemetry;
            private readonly INodeProviderContext m_server;
            private readonly ApplicationConfiguration m_configuration;
            private StagedOpenUsdHost? m_mount;
            private XRegistryRegistrationNodeManager? m_registry;

            /// <summary>
            /// The test-owned monitored-item queue factory.
            /// </summary>
            private readonly MonitoredItemQueueFactory m_queues;
        }

        /// <summary>
        /// Registers the OPC UA base model offline so its types reach the server's type tree.
        /// </summary>
        private sealed class BaseModelNodeManager : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates a manager without any namespace of its own.
            /// </summary>
            public BaseModelNodeManager(IServerInternal server, ApplicationConfiguration configuration)
                : base(server.AsNodeProviderContext(), configuration, samplingPolicy: ValueSamplingPolicy.Always)
            {
            }

            /// <summary>
            /// Registers every namespace-0 node of the generated base model.
            /// </summary>
            public async ValueTask ImportBaseModelAsync()
            {
                foreach (NodeState node in new NodeStateCollection().AddOpcUa(SystemContext))
                {
                    await AddressSpace.AddNodeAsync(node).ConfigureAwait(false);
                }
            }
        }
    }
}
