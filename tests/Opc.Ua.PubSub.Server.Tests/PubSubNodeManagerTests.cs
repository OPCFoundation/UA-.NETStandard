// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.PubSub.Application;
using Opc.Ua.PubSub.Security;
using Opc.Ua.PubSub.Security.Sks;
using Opc.Ua.PubSub.Tests;
using Opc.Ua.PubSub.Transports;
using Opc.Ua.Server;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Server.Tests
{
    /// <summary>
    /// Coverage for <see cref="PubSubNodeManager"/> and
    /// <see cref="PubSubNodeManagerFactory"/>: namespace
    /// registration, address-space initialization, method-handler
    /// binding through a mocked
    /// <see cref="IServerNodeManager"/>, and default
    /// SecurityGroup seeding.
    /// </summary>
    [TestFixture]
    [TestSpec("9.1.5", Summary = "PublishSubscribe Object mounting")]
    [TestSpec("9.1.10", Summary = "Status.State binding")]
    public class PubSubNodeManagerTests
    {
        private static readonly string[] s_eventIdAlias = ["EventId"];

        [Test]
        public async Task CreateAddressSpaceAsync_BindsStandardMethods()
        {
            using var harness = new Harness();

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.That(harness.Manager.AreMethodsBound, Is.True);
            Assert.That(harness.Manager.StatusBinding, Is.Not.Null);
            Assert.That(harness.Manager.StatusBinding!.StateBound, Is.True);
            Assert.That(harness.EnableMethod.OnCall, Is.Not.Null);
            Assert.That(harness.DisableMethod.OnCall, Is.Not.Null);
            Assert.That(harness.SetSecurityKeysMethod.OnCall, Is.Not.Null);
            Assert.That(harness.AddConnectionMethod.OnCall, Is.Not.Null);
            Assert.That(harness.RemoveConnectionMethod.OnCall, Is.Not.Null);
        }

        /// <summary>
        /// The Call service checks the Method's RolePermissions before the handler runs, so a
        /// pushing SKS that holds only SecurityKeyServerPush must be granted Call on SetSecurityKeys.
        /// </summary>
        [Test]
        public async Task SetSecurityKeysGrantsCallToSecurityKeyServerPushAndSecurityAdminAsync()
        {
            using var harness = new Harness();

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            var callers = new List<NodeId>();
            foreach (RolePermissionType permission in harness.SetSecurityKeysMethod.RolePermissions.Span)
            {
                if ((permission.Permissions & (uint)PermissionType.Call) != 0)
                {
                    callers.Add(permission.RoleId);
                }
            }
            Assert.That(callers, Is.EquivalentTo(s_setSecurityKeysCallers));
        }

        private static readonly NodeId[] s_setSecurityKeysCallers =
            [ObjectIds.WellKnownRole_SecurityAdmin, ObjectIds.WellKnownRole_SecurityKeyServerPush];

        [Test]
        public async Task CreateAddressSpaceAsync_WhenSksExposed_BindsSecurityKeyMethods()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.GetSecurityKeysMethod.OnCall, Is.Not.Null);
                Assert.That(harness.GetSecurityGroupMethod.OnCall, Is.Not.Null);
                Assert.That(harness.AddSecurityGroupMethod.OnCall, Is.Not.Null);
                Assert.That(harness.RemoveSecurityGroupMethod.OnCall, Is.Not.Null);
            });
        }

        [Test]
        public async Task HostedSksAwaitsAuthoritativeCatalogAndKeyRequestAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            CancellationToken ct = timeout.Token;
            var group = new SksSecurityGroup(
                "shared-group", PubSubSecurityPolicyUri.PubSubAes128Ctr, TimeSpan.FromMinutes(1), 2, 1, default,
                ["publisher"]);
            var keys = new TaskCompletionSource<SksKeyResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var groupIds = new TaskCompletionSource<ArrayOf<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new Mock<IPubSubKeyServiceServer>(MockBehavior.Strict);
            Mock<IAsyncPubSubSecurityGroupCatalog> catalog = service.As<IAsyncPubSubSecurityGroupCatalog>();
            catalog.Setup(sks => sks.GetSecurityGroupIdsAsync(ct))
                .Returns(new ValueTask<ArrayOf<string>>(groupIds.Task.WaitAsync(ct)));
            service.Setup(sks => sks.GetSecurityGroupAsync(group.SecurityGroupId, ct))
                .Returns(new ValueTask<SksSecurityGroup?>(group));
            service.Setup(sks => sks.GetSecurityKeysAsync(
                    "publisher", It.Is<SksKeyRequest>(request => request.SecurityGroupId == group.SecurityGroupId),
                    It.IsAny<ArrayOf<NodeId>>(), ct))
                .Returns(new ValueTask<SksKeyResponse>(keys.Task.WaitAsync(ct)));
            using var harness = new Harness(
                opt => opt.ExposeSecurityKeyService = true, includeSks: true, keyService: service.Object);

            Task create = harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>(), ct).AsTask();
            Assert.That(create.IsCompleted, Is.False);
            groupIds.SetResult([group.SecurityGroupId]);
            await create.ConfigureAwait(false);
            Assert.That(harness.Manager.MethodHandlers.TryGetSecurityGroupNodeId(group.SecurityGroupId), Is.Not.Null);

            MethodState method = harness.GetSecurityKeysMethod;
            method.Executable = true;
            method.UserExecutable = true;
            method.InputArguments = PropertyState<ArrayOf<Argument>>.With<StructureBuilder<Argument>>(method);
            method.InputArguments.Value =
            [
                new Argument { DataType = DataTypeIds.String, ValueRank = ValueRanks.Scalar },
                new Argument { DataType = DataTypeIds.UInt32, ValueRank = ValueRanks.Scalar },
                new Argument { DataType = DataTypeIds.UInt32, ValueRank = ValueRanks.Scalar }
            ];
            method.OutputArguments = PropertyState<ArrayOf<Argument>>.With<StructureBuilder<Argument>>(method);
            method.OutputArguments.Value =
            [
                new Argument { DataType = DataTypeIds.String, ValueRank = ValueRanks.Scalar },
                new Argument { DataType = DataTypeIds.UInt32, ValueRank = ValueRanks.Scalar },
                new Argument { DataType = DataTypeIds.ByteString, ValueRank = ValueRanks.OneDimension },
                new Argument { DataType = DataTypeIds.Double, ValueRank = ValueRanks.Scalar },
                new Argument { DataType = DataTypeIds.Double, ValueRank = ValueRanks.Scalar }
            ];
            var context = new SystemContext(NUnitTelemetryContext.Create())
            {
                UserId = "publisher",
                NamespaceUris = harness.Context.NamespaceUris,
                TypeTable = harness.Context.TypeTable
            };
            var outputs = new List<Variant>();
            Task<ServiceResult> call = method.CallAsync(
                context, ObjectIds.PublishSubscribe,
                [Variant.From(group.SecurityGroupId), Variant.From(0u), Variant.From(1u)],
                new List<ServiceResult>(), outputs, ct).AsTask();
            Assert.That(call.IsCompleted, Is.False);
            keys.SetResult(new SksKeyResponse(
                group.SecurityPolicyUri, 5, [new byte[52]], group.KeyLifetime, group.KeyLifetime));

            Assert.That(ServiceResult.IsGood(await call.ConfigureAwait(false)), Is.True);
            Assert.That(outputs, Has.Count.EqualTo(5));
            Assert.That(outputs[1].TryGetValue(out uint tokenId), Is.True);
            Assert.That(tokenId, Is.EqualTo(5u));
        }

        [Test]
        public async Task CreateAddressSpaceAsync_WhenConfigMethodsDisabled_SkipsAddRemove()
        {
            using var harness = new Harness(opt => opt.ExposeConfigurationMethods = false);

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.That(harness.SetSecurityKeysMethod.OnCall, Is.Null);
            Assert.That(harness.AddConnectionMethod.OnCall, Is.Null);
            Assert.That(harness.RemoveConnectionMethod.OnCall, Is.Null);
            // Enable/Disable on PubSubStatusType is always bound — those
            // belong to the Status object, not the configuration set.
            Assert.That(harness.EnableMethod.OnCall, Is.Not.Null);
        }

        [Test]
        public async Task CreateAddressSpaceAsync_WithDefaultSecurityGroup_SeedsGroup()
        {
            using var harness = new Harness(opt =>
            {
                opt.ExposeSecurityKeyService = true;
                opt.DefaultSecurityGroupId = "seed-grp";
                opt.DefaultSecurityPolicyUri = PubSubSecurityPolicyUri.PubSubAes128Ctr;
                opt.DefaultKeyLifetimeMs = 60_000;
            }, includeSks: true);

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.That(((string[]?)harness.SksServer.SecurityGroupIds) ?? [], Contains.Item("seed-grp"));
        }

        [Test]
        public async Task CreateAddressSpaceAsync_WithSeededExistingGroup_DoesNotDuplicate()
        {
            using var harness = new Harness(opt =>
            {
                opt.ExposeSecurityKeyService = true;
                opt.DefaultSecurityGroupId = "preexisting";
            }, includeSks: true);
            await harness.SksServer.AddSecurityGroupAsync(new SksSecurityGroup(
                "preexisting",
                PubSubSecurityPolicyUri.PubSubAes128Ctr,
                TimeSpan.FromMinutes(1),
                2, 2, Array.Empty<PubSubSecurityKey>())).ConfigureAwait(false);

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.That(harness.SksServer.SecurityGroupIds, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task SecurityGroupNodeGrantsCallToAdministratorsWithoutChangingKeyAccess()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            var outputs = new List<Variant>();

            // The permissions of the group name its key consumers only.
            ArrayOf<ExtensionObject> rolePermissions =
            [
                new ExtensionObject(new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Operator,
                    Permissions = (uint)PermissionType.Call
                })
            ];
            ServiceResult addResult = await harness.AddSecurityGroupMethod.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From("consumer-group"),
                    Variant.From(60_000.0),
                    Variant.From(PubSubSecurityPolicyUri.PubSubAes128Ctr),
                    Variant.From(1U),
                    Variant.From(1U),
                    Variant.From(rolePermissions)),
                outputs).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(addResult), Is.True);
            Assert.That(outputs[1].TryGetValue(out NodeId groupNodeId), Is.True);
            BaseObjectState groupNode = harness.Manager.FindPredefinedNode<BaseObjectState>(groupNodeId);
            SksSecurityGroup? group = await harness.SksServer
                .GetSecurityGroupAsync("consumer-group").ConfigureAwait(false);

            // The Call service checks Call on the Object as well as on the
            // Method, so the roles that manage the group need it on the node.
            var callers = new List<NodeId>();
            foreach (RolePermissionType permission in groupNode.RolePermissions.Span)
            {
                if (((PermissionType)permission.Permissions & PermissionType.Call) != 0)
                {
                    callers.Add(permission.RoleId);
                }
            }
            Assert.Multiple(() =>
            {
                Assert.That(callers, Has.Member(ObjectIds.WellKnownRole_Operator));
                Assert.That(callers, Has.Member(ObjectIds.WellKnownRole_SecurityAdmin));
                Assert.That(callers, Has.Member(ObjectIds.WellKnownRole_SecurityKeyServerAdmin));
                // Key access is decided by the group itself and is unchanged.
                Assert.That(group, Is.Not.Null);
                Assert.That(group!.RolePermissions.Count, Is.EqualTo(1));
                Assert.That(group.RolePermissions[0].RoleId, Is.EqualTo(ObjectIds.WellKnownRole_Operator));
            });
        }

        [Test]
        [TestSpec("8.3.4", Summary = "AddSecurityGroup returns a browseable SecurityGroupType node")]
        [TestSpec("8.4.2", Summary = "SecurityGroupType InvalidateKeys is callable")]
        [TestSpec("8.4.3", Summary = "SecurityGroupType ForceKeyRotation is callable")]
        public async Task AddSecurityGroupMaterializesRoutableNodeAndKeyMethods()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            var outputs = new List<Variant>();
            ArrayOf<ExtensionObject> rolePermissions =
            [
                new ExtensionObject(new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_SecurityAdmin,
                    Permissions = (uint)PermissionType.Call
                })
            ];

            ServiceResult addResult = await harness.AddSecurityGroupMethod.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From("rd3-group"),
                    Variant.From(60_000.0),
                    Variant.From(PubSubSecurityPolicyUri.PubSubAes128Ctr),
                    Variant.From(1U),
                    Variant.From(1U),
                    Variant.From(rolePermissions)),
                outputs).ConfigureAwait(false);
            Assert.That(outputs[1].TryGetValue(out NodeId groupNodeId), Is.True);
            BaseObjectState groupNode = harness.Manager.FindPredefinedNode<BaseObjectState>(groupNodeId);
            var invalidate = (MethodState)groupNode.FindChild(
                harness.Context,
                new QualifiedName("InvalidateKeys", harness.Manager.AddressSpaceNamespaceIndex))!;
            var rotate = (MethodState)groupNode.FindChild(
                harness.Context,
                new QualifiedName("ForceKeyRotation", harness.Manager.AddressSpaceNamespaceIndex))!;
            SksKeyResponse before = await harness.SksServer.GetSecurityKeysAsync(
                "admin",
                new SksKeyRequest("rd3-group", 0, 1),
                [ObjectIds.WellKnownRole_SecurityAdmin]).ConfigureAwait(false);

            ServiceResult rotateResult = await rotate.InvokeAsync(
                harness.Context,
                [],
                []).ConfigureAwait(false);
            SksKeyResponse afterRotate = await harness.SksServer.GetSecurityKeysAsync(
                "admin",
                new SksKeyRequest("rd3-group", 0, 1),
                [ObjectIds.WellKnownRole_SecurityAdmin]).ConfigureAwait(false);
            ServiceResult invalidateResult = await invalidate.InvokeAsync(
                harness.Context,
                [],
                []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(StatusCode.IsGood(addResult.StatusCode), Is.True);
                Assert.That(groupNode, Is.Not.Null);
                Assert.That(groupNode.TypeDefinitionId, Is.EqualTo(new NodeId(15471u)));
                // SecurityAdmin from the group plus SecurityKeyServerAdmin.
                Assert.That(groupNode.RolePermissions, Has.Count.EqualTo(2));
                Assert.That(StatusCode.IsGood(rotateResult.StatusCode), Is.True);
                Assert.That(afterRotate.FirstTokenId, Is.Not.EqualTo(before.FirstTokenId));
                Assert.That(StatusCode.IsGood(invalidateResult.StatusCode), Is.True);
            });
        }

        [Test]
        [TestSpec("8.7.2", Summary = "KeyPushTargets AddPushTarget materializes PubSubKeyPushTargetType")]
        [TestSpec("8.6.3", Summary = "Push targets connect SecurityGroups")]
        [TestSpec("8.6.6", Summary = "TriggerKeyUpdate pushes keys to the target")]
        public async Task KeyPushTargetCanBeAddedConnectedTriggeredAndRemoved()
        {
            var pushProvider = new PushSecurityKeyProvider("push-endpoint", NUnitTelemetryContext.Create());
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true, pushProvider: pushProvider);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            await harness.SksServer.AddSecurityGroupAsync(new SksSecurityGroup(
                "rd4-group",
                PubSubSecurityPolicyUri.PubSubAes128Ctr,
                TimeSpan.FromMinutes(1),
                1,
                1,
                Array.Empty<PubSubSecurityKey>(),
                rolePermissions:
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_SecurityAdmin,
                        Permissions = (uint)PermissionType.Call
                    }
                ])).ConfigureAwait(false);
            await harness.Manager.RebuildSksAddressSpaceForTestsAsync().ConfigureAwait(false);
            NodeId groupNodeId = harness.Manager.MethodHandlers.TryGetSecurityGroupNodeId("rd4-group") ?? NodeId.Null;
            var addOutputs = new List<Variant>();

            ServiceResult addResult = await harness.AddPushTargetMethod.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From("target-app"),
                    Variant.From("push-endpoint"),
                    Variant.From(PubSubSecurityPolicyUri.PubSubAes128Ctr),
                    Variant.From(UserTokenType.Anonymous),
                    Variant.From((ushort)1),
                    Variant.From(1_000.0)),
                addOutputs).ConfigureAwait(false);
            Assert.That(addOutputs[0].TryGetValue(out NodeId targetNodeId), Is.True);
            BaseObjectState targetNode = harness.Manager.FindPredefinedNode<BaseObjectState>(targetNodeId);
            var connect = (MethodState)targetNode.FindChild(
                harness.Context,
                new QualifiedName("ConnectSecurityGroups", harness.Manager.AddressSpaceNamespaceIndex))!;
            var trigger = (MethodState)targetNode.FindChild(
                harness.Context,
                new QualifiedName("TriggerKeyUpdate", harness.Manager.AddressSpaceNamespaceIndex))!;
            MethodState remove = harness.RemovePushTargetMethod;
            var connectOutputs = new List<Variant>();

            ServiceResult connectResult = await connect.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(new ArrayOf<NodeId>(new[] { groupNodeId }))),
                connectOutputs).ConfigureAwait(false);
            ServiceResult triggerResult = await trigger.InvokeAsync(harness.Context, [], []).ConfigureAwait(false);
            PubSubSecurityKey pushed = await pushProvider.GetCurrentKeyAsync().ConfigureAwait(false);
            ServiceResult removeResult = await remove.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(targetNodeId)),
                []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(StatusCode.IsGood(addResult.StatusCode), Is.True);
                Assert.That(targetNode.TypeDefinitionId, Is.EqualTo(new NodeId(25337u)));
                Assert.That(StatusCode.IsGood(connectResult.StatusCode), Is.True);
                Assert.That(StatusCode.IsGood(triggerResult.StatusCode), Is.True);
                Assert.That(pushed.TokenId, Is.GreaterThan(0U));
                Assert.That(StatusCode.IsGood(removeResult.StatusCode), Is.True);
                Assert.That(harness.Manager.FindPredefinedNode<BaseObjectState>(targetNodeId), Is.Null);
            });
        }

        [Test]
        public async Task CreateAddressSpaceAsync_WithDiagnosticsExposureNone_SkipsBinding()
        {
            using var harness = new Harness(opt => opt.DiagnosticsExposure = PubSubDiagnosticsExposure.None);

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.That(harness.Manager.StatusBinding, Is.Null);
            Assert.That(harness.Manager.AreMethodsBound, Is.True);
        }

        [Test]
        [Category("SecurityRegression")]
        public async Task DynamicConfigurationMethodsAreRestrictedToAdministrativeRoles()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            ushort ns = harness.Manager.AddressSpaceNamespaceIndex;

            await harness.Application.AddConnectionAsync(new PubSubConnectionDataType
            {
                Name = "conn-acl",
                TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    Url = "opc.udp://224.0.0.22:4840"
                })
            }).ConfigureAwait(false);

            // The Call service evaluates only the Method node's own RolePermissions,
            // so every Method created in the PubSub namespace must carry them.
            BaseObjectState fileNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:configuration", ns))!;
            BaseObjectState connectionNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:connection:conn-acl", ns))!;
            BaseObjectState statusNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:connection:conn-acl:Status", ns))!;
            int checkedMethods = 0;
            foreach (BaseObjectState parent in new[] { fileNode, connectionNode, statusNode })
            {
                var children = new List<BaseInstanceState>();
                parent.GetChildren(harness.Context, children);
                foreach (BaseInstanceState child in children)
                {
                    if (child is MethodState method)
                    {
                        AssertRestrictedTo(method, ObjectIds.WellKnownRole_ConfigureAdmin);
                        checkedMethods++;
                    }
                }
            }
            // 8 file methods, 3 connection methods, Enable and Disable.
            Assert.That(checkedMethods, Is.EqualTo(13));

            var outputs = new List<Variant>();
            ArrayOf<ExtensionObject> rolePermissions =
            [
                new ExtensionObject(new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_AuthenticatedUser,
                    Permissions = (uint)PermissionType.Call
                })
            ];
            ServiceResult addResult = await harness.AddSecurityGroupMethod.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From("acl-group"),
                    Variant.From(60_000.0),
                    Variant.From(PubSubSecurityPolicyUri.PubSubAes128Ctr),
                    Variant.From(1U),
                    Variant.From(1U),
                    Variant.From(rolePermissions)),
                outputs).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(addResult), Is.True);
            Assert.That(outputs[1].TryGetValue(out NodeId groupNodeId), Is.True);
            BaseObjectState groupNode = harness.Manager.FindPredefinedNode<BaseObjectState>(groupNodeId);
            // A key consumer of the group (here every authenticated user) must
            // not thereby be able to invalidate or rotate its keys.
            foreach (string name in new[] { "InvalidateKeys", "ForceKeyRotation" })
            {
                var method = (MethodState)groupNode.FindChild(harness.Context, new QualifiedName(name, ns))!;
                AssertRestrictedTo(method, ObjectIds.WellKnownRole_SecurityKeyServerAdmin);
            }
        }

        private static void AssertRestrictedTo(MethodState method, NodeId administrativeRole)
        {
            string name = method.NodeId.ToString();
            bool administratorMayCall = false;
            foreach (RolePermissionType permission in method.RolePermissions.Span)
            {
                Assert.That(permission.RoleId, Is.Not.EqualTo(ObjectIds.WellKnownRole_Anonymous), name);
                Assert.That(permission.RoleId, Is.Not.EqualTo(ObjectIds.WellKnownRole_AuthenticatedUser), name);
                administratorMayCall |= permission.RoleId == administrativeRole &&
                    (permission.Permissions & (uint)PermissionType.Call) != 0;
            }
            Assert.That(administratorMayCall, Is.True, name);
            Assert.That(method.AccessRestrictions, Is.EqualTo(AccessRestrictionType.SigningRequired), name);
        }

        [Test]
        public async Task ConnectionAddWriterGroupMethodInjectsItsOwnerAndIsRestricted()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            NodeId connectionId = await harness.Application.AddConnectionAsync(new PubSubConnectionDataType
            {
                Name = "conn-inject",
                TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    Url = "opc.udp://224.0.0.22:4840"
                })
            }).ConfigureAwait(false);
            BaseObjectState connectionNode = harness.Manager.FindPredefinedNode<BaseObjectState>(connectionId);
            var addWriterGroup = (MethodState)connectionNode.FindChild(
                harness.Context,
                new QualifiedName("AddWriterGroup", harness.Manager.AddressSpaceNamespaceIndex))!;

            // The caller passes the configuration only; the owning connection
            // is injected in front of it, so a single argument is enough to get
            // past the argument count check and reach the type check of the
            // configuration argument.
            ServiceResult result = await addWriterGroup.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From("not a writer group")),
                []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(result.LocalizedText.Text, Does.Contain("argument 1"));
                Assert.That(
                    addWriterGroup.AccessRestrictions,
                    Is.EqualTo(AccessRestrictionType.SigningRequired));
                Assert.That(addWriterGroup.RolePermissions.Count, Is.GreaterThan(0));
            });
        }

        [Test]
        [TestSpec("9.1.3", Summary = "PubSubConnectionType instances are materialized under PublishSubscribe")]
        [TestSpec("9.1.10", Summary = "Per-instance Status exposes Enable and Disable methods")]
        public async Task ConfigurationMutation_MaterializesConnectionNodeAndStatusMethods()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            NodeId connectionId = await harness.Application.AddConnectionAsync(new PubSubConnectionDataType
            {
                Name = "conn-tree",
                TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    Url = "opc.udp://224.0.0.22:4840"
                })
            }).ConfigureAwait(false);

            BaseObjectState connectionNode = harness.Manager.FindPredefinedNode<BaseObjectState>(connectionId);
            BaseObjectState statusNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:connection:conn-tree:Status", harness.Manager.AddressSpaceNamespaceIndex));
            MethodState enable = harness.Manager.FindPredefinedNode<MethodState>(
                new NodeId("pubsub:connection:conn-tree:Status:Enable", harness.Manager.AddressSpaceNamespaceIndex));
            BaseDataVariableState version = harness.Manager.FindPredefinedNode<BaseDataVariableState>(
                new NodeId(
                    "pubsub:connection:conn-tree:ConfigurationVersion",
                    harness.Manager.AddressSpaceNamespaceIndex));

            Assert.Multiple(() =>
            {
                Assert.That(connectionId.NamespaceIndex, Is.EqualTo(harness.Manager.AddressSpaceNamespaceIndex));
                Assert.That(connectionNode, Is.Not.Null);
                Assert.That(connectionNode.TypeDefinitionId, Is.EqualTo(new NodeId(14209u)));
                Assert.That(statusNode, Is.Not.Null);
                Assert.That(enable.OnCall, Is.Not.Null);
                Assert.That(version, Is.Not.Null);
            });
        }

        [Test]
        [TestSpec("9.1.4.5", Summary = "DataSetFolderType AddDataSetFolder creates browseable folder nodes")]
        public async Task AddDataSetFolderMethod_MaterializesAndRemovesFolderNode()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState addFolder = harness.AddDataSetFolderMethod;
            var addOutputs = new List<Variant>();

            ServiceResult addResult = await addFolder.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From("folder1")),
                addOutputs).ConfigureAwait(false);
            Assert.That(addOutputs[0].TryGetValue(out NodeId folderId), Is.True);
            BaseObjectState folder = harness.Manager.FindPredefinedNode<BaseObjectState>(folderId);
            MethodState removeFolder = harness.RemoveDataSetFolderMethod;

            ServiceResult removeResult = await removeFolder.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(folderId)),
                []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(StatusCode.IsGood(addResult.StatusCode), Is.True);
                Assert.That(folder, Is.Not.Null);
                Assert.That(folder.TypeDefinitionId, Is.EqualTo(new NodeId(14477u)));
                Assert.That(StatusCode.IsGood(removeResult.StatusCode), Is.True);
                Assert.That(harness.Manager.FindPredefinedNode<BaseObjectState>(folderId), Is.Null);
            });
        }

        [Test]
        [TestSpec("9.1.4.5", Summary = "PublishSubscribe.PublishedDataSets holds the PublishedDataSet objects")]
        public async Task PublishedDataSetIsMaterializedUnderPublishSubscribePublishedDataSets()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            await harness.Application.AddPublishedDataSetAsync(new PublishedDataSetDataType
            {
                Name = "pds-parent",
                DataSetMetaData = new DataSetMetaDataType { Name = "pds-parent" },
                DataSetSource = new ExtensionObject(new PublishedDataItemsDataType
                {
                    PublishedData = []
                })
            }).ConfigureAwait(false);

            BaseObjectState dataSetNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId(
                    "pubsub:published-data-set:pds-parent",
                    harness.Manager.AddressSpaceNamespaceIndex));
            var placeholderChildren = new List<BaseInstanceState>();
            harness.DataSetFolderPlaceholderObject.GetChildren(harness.Context, placeholderChildren);

            Assert.Multiple(() =>
            {
                Assert.That(dataSetNode, Is.Not.Null);
                Assert.That(
                    dataSetNode?.Parent?.NodeId,
                    Is.EqualTo(ObjectIds.PublishSubscribe_PublishedDataSets));
                Assert.That(placeholderChildren, Is.Empty);
            });
        }

        [Test]
        [TestSpec("9.1.4.5", Summary = "PublishSubscribe.PublishedDataSets exposes the DataSetFolderType methods")]
        public void PublishedDataSetsMethodsAreMaterializedWithTheirInstanceNodeIds()
        {
            using var harness = new Harness();
            var publishedDataSets = new DataSetFolderState(null)
            {
                NodeId = ObjectIds.PublishSubscribe_PublishedDataSets,
                BrowseName = new QualifiedName("PublishedDataSets")
            };

            ArrayOf<MethodState> methods = PubSubNodeManager.AddPublishedDataSetsMethods(
                harness.Context,
                publishedDataSets);

            var ids = new List<(NodeId Method, NodeId Input, NodeId Output)>();
            foreach (MethodState method in methods)
            {
                ids.Add((
                    method.NodeId,
                    method.InputArguments?.NodeId ?? NodeId.Null,
                    method.OutputArguments?.NodeId ?? NodeId.Null));
                Assert.That(method.Parent, Is.SameAs(publishedDataSets));
            }

            Assert.That(ids, Is.EqualTo(new List<(NodeId, NodeId, NodeId)>
            {
                (new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItems),
                    new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItemsInputArguments),
                    new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItemsOutputArguments)),
                (new NodeId(PublishedDataSetsNodeIds.AddPublishedEvents),
                    new NodeId(PublishedDataSetsNodeIds.AddPublishedEventsInputArguments),
                    new NodeId(PublishedDataSetsNodeIds.AddPublishedEventsOutputArguments)),
                (new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItemsTemplate),
                    new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItemsTemplateInputArguments),
                    new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItemsTemplateOutputArguments)),
                (new NodeId(PublishedDataSetsNodeIds.RemovePublishedDataSet),
                    new NodeId(PublishedDataSetsNodeIds.RemovePublishedDataSetInputArguments),
                    NodeId.Null),
                (new NodeId(PublishedDataSetsNodeIds.AddDataSetFolder),
                    new NodeId(PublishedDataSetsNodeIds.AddDataSetFolderInputArguments),
                    new NodeId(PublishedDataSetsNodeIds.AddDataSetFolderOutputArguments)),
                (new NodeId(PublishedDataSetsNodeIds.RemoveDataSetFolder),
                    new NodeId(PublishedDataSetsNodeIds.RemoveDataSetFolderInputArguments),
                    NodeId.Null)
            }));
        }

        [Test]
        [TestSpec("9.1.4.5", Summary = "PublishSubscribe.PublishedDataSets instance methods are registered and callable")]
        public async Task CreateAddressSpaceAsyncGeneratedPublishedDataSetsRegistersBrowseableMethodsAndArguments()
        {
            using var harness = new Harness(materializePublishedDataSets: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            var publishSubscribe = (PublishSubscribeState)harness.PublishSubscribeObject;
            DataSetFolderState publishedDataSets = publishSubscribe.PublishedDataSets!;
            var expectedMethods = new (uint MethodId, uint InputArgumentsId, uint? OutputArgumentsId)[]
            {
                (PublishedDataSetsNodeIds.AddPublishedDataItems,
                    PublishedDataSetsNodeIds.AddPublishedDataItemsInputArguments,
                    PublishedDataSetsNodeIds.AddPublishedDataItemsOutputArguments),
                (PublishedDataSetsNodeIds.AddPublishedEvents,
                    PublishedDataSetsNodeIds.AddPublishedEventsInputArguments,
                    PublishedDataSetsNodeIds.AddPublishedEventsOutputArguments),
                (PublishedDataSetsNodeIds.AddPublishedDataItemsTemplate,
                    PublishedDataSetsNodeIds.AddPublishedDataItemsTemplateInputArguments,
                    PublishedDataSetsNodeIds.AddPublishedDataItemsTemplateOutputArguments),
                (PublishedDataSetsNodeIds.RemovePublishedDataSet,
                    PublishedDataSetsNodeIds.RemovePublishedDataSetInputArguments,
                    null),
                (PublishedDataSetsNodeIds.AddDataSetFolder,
                    PublishedDataSetsNodeIds.AddDataSetFolderInputArguments,
                    PublishedDataSetsNodeIds.AddDataSetFolderOutputArguments),
                (PublishedDataSetsNodeIds.RemoveDataSetFolder,
                    PublishedDataSetsNodeIds.RemoveDataSetFolderInputArguments,
                    null)
            };

            foreach ((uint methodId, uint inputArgumentsId, uint? outputArgumentsId) in expectedMethods)
            {
                MethodState method = harness.FindRegisteredNode<MethodState>(new NodeId(methodId))!;
                BaseVariableState inputArguments = harness.FindRegisteredNode<BaseVariableState>(
                    new NodeId(inputArgumentsId))!;

                Assert.Multiple(() =>
                {
                    Assert.That(method, Is.Not.Null);
                    Assert.That(method.Parent, Is.SameAs(publishedDataSets));
                    Assert.That(inputArguments, Is.SameAs(method.InputArguments));
                    Assert.That(
                        method.FindChild(harness.Context, QualifiedName.From(BrowseNames.InputArguments)),
                        Is.SameAs(inputArguments));
                });

                if (outputArgumentsId is uint outputId)
                {
                    BaseVariableState outputArguments = harness.FindRegisteredNode<BaseVariableState>(
                        new NodeId(outputId))!;
                    Assert.Multiple(() =>
                    {
                        Assert.That(outputArguments, Is.SameAs(method.OutputArguments));
                        Assert.That(
                            method.FindChild(harness.Context, QualifiedName.From(BrowseNames.OutputArguments)),
                            Is.SameAs(outputArguments));
                    });
                }
            }

            MethodState addPublishedEvents = harness.FindRegisteredNode<MethodState>(
                new NodeId(PublishedDataSetsNodeIds.AddPublishedEvents))!;
            var selectedField = new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = new ArrayOf<QualifiedName>(new[] { new QualifiedName(BrowseNames.EventId) }),
                AttributeId = Attributes.Value
            };
            var outputs = new List<Variant>();
            var argumentErrors = new List<ServiceResult>();

            ServiceResult result = await addPublishedEvents.CallAsync(
                harness.Context,
                ObjectIds.PublishSubscribe_PublishedDataSets,
                BuildArray(
                    Variant.From("pds-events"),
                    Variant.From(ObjectIds.Server),
                    Variant.From(new ArrayOf<string>(s_eventIdAlias)),
                    Variant.From(Array.Empty<DataSetFieldFlags>()),
                    Variant.FromStructure(new ArrayOf<SimpleAttributeOperand>(new[] { selectedField })),
                    Variant.From(new ExtensionObject(new ContentFilter()))),
                argumentErrors,
                outputs).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);
                Assert.That(argumentErrors, Is.All.Matches<ServiceResult>(ServiceResult.IsGood));
                Assert.That(addPublishedEvents.OutputArguments!.Value, Has.Count.EqualTo(2));
                Assert.That(addPublishedEvents.OutputArguments.Value![0].Name, Is.EqualTo("ConfigurationVersion"));
                Assert.That(addPublishedEvents.OutputArguments.Value[1].Name, Is.EqualTo("DataSetNodeId"));
                Assert.That(outputs, Has.Count.EqualTo(2));
                Assert.That(outputs[0].TryGetValue(out ExtensionObject configurationVersion), Is.True);
                Assert.That(
                    configurationVersion.TryGetValue(out ConfigurationVersionDataType? _),
                    Is.True);
                Assert.That(outputs[1].TryGetValue(out NodeId dataSetNodeId), Is.True);
                Assert.That(dataSetNodeId.IsNull, Is.False);
            });
        }

        [Test]
        public void PublishedDataSetsMethodThatWasNotCreatedIsAConfigurationError()
        {
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => PubSubNodeManager.AssignInstanceIds(
                    null,
                    "AddDataSetFolder",
                    PublishedDataSetsNodeIds.AddDataSetFolder,
                    PublishedDataSetsNodeIds.AddDataSetFolderInputArguments,
                    PublishedDataSetsNodeIds.AddDataSetFolderOutputArguments))!;

            Assert.Multiple(() =>
            {
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
                Assert.That(ex.Message, Does.Contain("AddDataSetFolder (i=17398)"));
            });
        }

        [TestCase(false, true, true, "has no InputArguments",
            TestName = "PublishedDataSetsMethodWithoutInputArgumentsIsAConfigurationError")]
        [TestCase(true, true, false, "that its standard declaration does not have",
            TestName = "PublishedDataSetsMethodWithUndeclaredOutputArgumentsIsAConfigurationError")]
        [TestCase(true, false, true, "has no OutputArguments",
            TestName = "PublishedDataSetsMethodWithoutDeclaredOutputArgumentsIsAConfigurationError")]
        public void PublishedDataSetsMethodWhoseArgumentsDoNotMatchIsAConfigurationError(
            bool hasInputArguments,
            bool hasOutputArguments,
            bool declaresOutputArguments,
            string mismatch)
        {
            var method = new MethodState(null) { BrowseName = new QualifiedName("AddDataSetFolder") };
            if (hasInputArguments)
            {
                method.InputArguments = PropertyState<ArrayOf<Argument>>.With<StructureBuilder<Argument>>(method);
            }
            if (hasOutputArguments)
            {
                method.OutputArguments = PropertyState<ArrayOf<Argument>>.With<StructureBuilder<Argument>>(method);
            }

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => PubSubNodeManager.AssignInstanceIds(
                    method,
                    "AddDataSetFolder",
                    PublishedDataSetsNodeIds.AddDataSetFolder,
                    PublishedDataSetsNodeIds.AddDataSetFolderInputArguments,
                    declaresOutputArguments ? PublishedDataSetsNodeIds.AddDataSetFolderOutputArguments : null))!;

            Assert.Multiple(() =>
            {
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
                Assert.That(ex.Message, Does.Contain("AddDataSetFolder (i=17398)"));
                Assert.That(ex.Message, Does.Contain(mismatch));
                Assert.That(method.NodeId, Is.EqualTo(NodeId.Null));
            });
        }

        [Test]
        [TestSpec("9.1.4.5", Summary = "PublishSubscribe.PublishedDataSets exposes the DataSetFolderType methods")]
        public async Task PublishedDataSetsInstanceMethodsAreBound()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.AddPublishedDataItemsMethod.OnCall, Is.Not.Null);
                Assert.That(harness.AddPublishedEventsMethod.OnCall, Is.Not.Null);
                Assert.That(harness.AddPublishedDataItemsTemplateMethod.OnCall, Is.Not.Null);
                Assert.That(harness.RemovePublishedDataSetMethod.OnCall, Is.Not.Null);
                Assert.That(harness.AddDataSetFolderMethod.OnCall, Is.Not.Null);
                Assert.That(harness.RemoveDataSetFolderMethod.OnCall, Is.Not.Null);
                Assert.That(harness.PlaceholderAddPublishedDataItemsMethod.OnCall, Is.Null);
                Assert.That(harness.PlaceholderAddDataSetFolderMethod.OnCall, Is.Null);
            });
        }

        [Test]
        [TestSpec("9.1.4.5", Summary = "PublishedDataSets.AddPublishedDataItems adds a PublishedDataSet below it")]
        public async Task PublishedDataSetsAddPublishedDataItemsMaterializesTheDataSetBelowIt()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState add = harness.AddPublishedDataItemsMethod;
            var outputs = new List<Variant>();
            var variable = new PublishedVariableDataType
            {
                PublishedVariable = new NodeId(Variables.Server_ServerStatus_CurrentTime),
                AttributeId = Attributes.Value
            };
            ArrayOf<string> fieldAliases = ["CurrentTime"];

            ServiceResult result = await add.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From("pds-method"),
                    Variant.From(fieldAliases),
                    Variant.From(Array.Empty<DataSetFieldFlags>()),
                    Variant.FromStructure(new ArrayOf<PublishedVariableDataType>(new[] { variable }))),
                outputs).ConfigureAwait(false);

            BaseObjectState dataSetNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId(
                    "pubsub:published-data-set:pds-method",
                    harness.Manager.AddressSpaceNamespaceIndex));
            Assert.Multiple(() =>
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);
                Assert.That(dataSetNode, Is.Not.Null);
                Assert.That(
                    dataSetNode?.Parent?.NodeId,
                    Is.EqualTo(ObjectIds.PublishSubscribe_PublishedDataSets));
            });
        }

        [Test]
        [TestSpec("9.1.4.5", Summary = "PublishedDataSets.AddPublishedEvents returns its declared outputs")]
        public async Task PublishedDataSetsAddPublishedEventsReturnsConfigurationVersionThenDataSetId()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState add = harness.AddPublishedEventsMethod;
            var outputs = new List<Variant>();
            var selectedField = new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = new ArrayOf<QualifiedName>(new[] { new QualifiedName(BrowseNames.EventId) }),
                AttributeId = Attributes.Value
            };

            ServiceResult result = await add.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From("pds-events"),
                    Variant.From(ObjectIds.Server),
                    Variant.From(new ArrayOf<string>(s_eventIdAlias)),
                    Variant.From(Array.Empty<DataSetFieldFlags>()),
                    Variant.FromStructure(new ArrayOf<SimpleAttributeOperand>(new[] { selectedField })),
                    Variant.From(new ExtensionObject(new ContentFilter()))),
                outputs).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);
                Assert.That(outputs, Has.Count.EqualTo(2));
                Assert.That(outputs[0].TryGetValue(out ExtensionObject configurationVersion), Is.True);
                Assert.That(
                    configurationVersion.TryGetValue(out ConfigurationVersionDataType? _),
                    Is.True);
                Assert.That(outputs[1].TryGetValue(out NodeId dataSetId), Is.True);
                Assert.That(dataSetId.IsNull, Is.False);
            });
        }

        [Test]
        [TestSpec("9.1.3.7", Summary = "PubSubConfigurationType exposes FileType-style import/export")]
        public async Task PubSubConfigurationFileMethods_ReadAndCloseAndUpdateConfiguration()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            BaseObjectState fileNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:configuration", harness.Manager.AddressSpaceNamespaceIndex))!;
            var open = (MethodState)fileNode.FindChild(
                harness.Context,
                new QualifiedName("Open", harness.Manager.AddressSpaceNamespaceIndex))!;
            var read = (MethodState)fileNode.FindChild(
                harness.Context,
                new QualifiedName("Read", harness.Manager.AddressSpaceNamespaceIndex))!;
            var reserve = (MethodState)fileNode.FindChild(
                harness.Context,
                new QualifiedName("ReserveIds", harness.Manager.AddressSpaceNamespaceIndex))!;
            var closeAndUpdate = (MethodState)fileNode.FindChild(
                harness.Context,
                new QualifiedName("CloseAndUpdate", harness.Manager.AddressSpaceNamespaceIndex))!;
            var reserveOutputs = new List<Variant>();
            ServiceResult reserveResult = await reserve.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(Profiles.PubSubUdpUadpTransport), Variant.From((ushort)1), Variant.From((ushort)1)),
                reserveOutputs).ConfigureAwait(false);
            var openReadOutputs = new List<Variant>();
            await open.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From((byte)1)),
                openReadOutputs).ConfigureAwait(false);
            Assert.That(openReadOutputs[0].TryGetValue(out uint readHandle), Is.True);
            var readOutputs = new List<Variant>();

            ServiceResult readResult = await read.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(readHandle), Variant.From(4096)),
                readOutputs).ConfigureAwait(false);
            Assert.That(readOutputs[0].TryGetValue(out ArrayOf<byte> payload), Is.True);
            var openWriteOutputs = new List<Variant>();
            await open.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From((byte)2)),
                openWriteOutputs).ConfigureAwait(false);
            Assert.That(openWriteOutputs[0].TryGetValue(out uint writeHandle), Is.True);
            var write = (MethodState)fileNode.FindChild(
                harness.Context,
                new QualifiedName("Write", harness.Manager.AddressSpaceNamespaceIndex))!;
            await write.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(writeHandle), Variant.From(payload)),
                []).ConfigureAwait(false);
            var updateOutputs = new List<Variant>();

            ServiceResult updateResult = await closeAndUpdate.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(writeHandle), Variant.From(false), Variant.Null),
                updateOutputs).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(StatusCode.IsGood(readResult.StatusCode), Is.True);
                Assert.That(StatusCode.IsGood(reserveResult.StatusCode), Is.True);
                Assert.That(reserveOutputs[1].TryGetValue(out ArrayOf<uint> writerIds), Is.True);
                Assert.That(writerIds, Has.Count.EqualTo(1));
                Assert.That(payload, Is.Not.Empty);
                Assert.That(StatusCode.IsGood(updateResult.StatusCode), Is.True);
                Assert.That(updateOutputs[0].TryGetValue(out bool applied), Is.True);
                Assert.That(applied, Is.True);
            });
        }

        [Test]
        public void Constructor_NullArgs_Throw()
        {
            using var harness = new Harness();
            // The harness already produced one Manager, so use its
            // collaborators to exercise null-arg paths for the
            // public constructor.
            ApplicationConfiguration config = harness.Configuration;
            IPubSubApplication app = harness.Application;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var options = new PubSubServerOptions();

            Assert.Multiple(() =>
            {
                Assert.That(() => new PubSubNodeManager(
                    harness.MockServer.Object.AsNodeProviderContext(), config, null!, null, options, telemetry),
                    Throws.ArgumentNullException);
                Assert.That(() => new PubSubNodeManager(
                    harness.MockServer.Object.AsNodeProviderContext(), config, app, null, null!, telemetry),
                    Throws.ArgumentNullException);
                Assert.That(() => new PubSubNodeManager(
                    harness.MockServer.Object.AsNodeProviderContext(), config, app, null, options, null!),
                    Throws.ArgumentNullException);
            });
        }

        [Test]
        public async Task Factory_CreateAsync_ReturnsNodeManager()
        {
            using var harness = new Harness();
            var factory = new PubSubNodeManagerFactory(
                harness.Application,
                null,
                new PubSubServerOptions(),
                NUnitTelemetryContext.Create());

            Assert.That(factory.NamespacesUris, Is.Not.Empty);
            IAsyncNodeManager nm = await factory.CreateAsync(harness.MockServer.Object.AsNodeProviderContext(), harness.Configuration)
                .ConfigureAwait(false);

            Assert.That(nm, Is.InstanceOf<PubSubNodeManager>());
            (nm as IDisposable)?.Dispose();
        }

        [Test]
        public void Factory_NullArgs_Throw()
        {
            using var harness = new Harness();
            var options = new PubSubServerOptions();
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            Assert.Multiple(() =>
            {
                Assert.That(() => new PubSubNodeManagerFactory(null!, null, options, telemetry),
                    Throws.ArgumentNullException);
                Assert.That(() => new PubSubNodeManagerFactory(harness.Application, null, null!, telemetry),
                    Throws.ArgumentNullException);
                Assert.That(() => new PubSubNodeManagerFactory(harness.Application, null, options, null!),
                    Throws.ArgumentNullException);
            });
        }

        private static ArrayOf<Variant> BuildArray(params Variant[] values)
        {
            return new ArrayOf<Variant>(values);
        }

        private sealed class Harness : IDisposable
        {
            public Harness(
                Action<PubSubServerOptions>? configure = null,
                bool includeSks = false,
                PushSecurityKeyProvider? pushProvider = null,
                bool materializePublishedDataSets = false,
                IPubSubKeyServiceServer? keyService = null)
            {
                MockServer = new Mock<IServerInternal>();
                NamespaceTable = new NamespaceTable();
                NamespaceTable.Append(Namespaces.OpcUa);
                MockServer.Setup(s => s.NamespaceUris).Returns(NamespaceTable);
                MockServer.Setup(s => s.ServerUris).Returns(new StringTable());
                MockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
                var typeTree = new TypeTable(NamespaceTable);
                if (materializePublishedDataSets)
                {
                    typeTree.AddSubtype(DataTypeIds.BaseDataType, NodeId.Null);
                    typeTree.AddSubtype(DataTypeIds.Structure, DataTypeIds.BaseDataType);
                    typeTree.AddSubtype(DataTypeIds.Enumeration, DataTypeIds.BaseDataType);
                    typeTree.AddSubtype(new NodeId(15904u), DataTypeIds.Enumeration);
                    typeTree.AddSubtype(new NodeId(601u), DataTypeIds.Structure);
                    typeTree.AddSubtype(new NodeId(586u), DataTypeIds.Structure);
                }
                MockServer.Setup(s => s.TypeTree).Returns(typeTree);

                var mockMaster = new Mock<IMasterNodeManager>();
                var mockNamespaceMetadata = new Mock<INamespaceMetadataService>();
                MockServer.Setup(s => s.NamespaceMetadata).Returns(mockNamespaceMetadata.Object);
                MockServer.Setup(s => s.NodeManager).Returns(mockMaster.Object);

                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                MockServer.Setup(s => s.Telemetry).Returns(telemetry);

                m_queueFactory = new MonitoredItemQueueFactory(telemetry);
                MockServer.Setup(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);

                Context = new ServerSystemContext(MockServer.Object);
                MockServer.Setup(s => s.DefaultSystemContext).Returns(Context);

                Configuration = new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration
                    {
                        MaxNotificationQueueSize = 100,
                        MaxDurableNotificationQueueSize = 200
                    }
                };

                EnableMethod = NewMethod(17407);
                DisableMethod = NewMethod(17408);
                SetSecurityKeysMethod = NewMethod(17364);
                AddConnectionMethod = NewMethod(17366);
                RemoveConnectionMethod = NewMethod(17369);
                GetSecurityKeysMethod = NewMethod(15215);
                GetSecurityGroupMethod = NewMethod(15440);
                AddSecurityGroupMethod = NewMethod(15444);
                RemoveSecurityGroupMethod = NewMethod(15447);
                AddPushTargetMethod = NewMethod(25441);
                RemovePushTargetMethod = NewMethod(25444);
                AddDataSetFolderMethod = NewMethod(PublishedDataSetsNodeIds.AddDataSetFolder);
                RemoveDataSetFolderMethod = NewMethod(PublishedDataSetsNodeIds.RemoveDataSetFolder);
                AddPublishedDataItemsMethod = NewMethod(PublishedDataSetsNodeIds.AddPublishedDataItems);
                AddPublishedEventsMethod = NewMethod(PublishedDataSetsNodeIds.AddPublishedEvents);
                AddPublishedDataItemsTemplateMethod = NewMethod(PublishedDataSetsNodeIds.AddPublishedDataItemsTemplate);
                RemovePublishedDataSetMethod = NewMethod(PublishedDataSetsNodeIds.RemovePublishedDataSet);
                PlaceholderAddPublishedDataItemsMethod =
                    NewMethod(PublishedDataSetsNodeIds.PlaceholderAddPublishedDataItems);
                PlaceholderAddDataSetFolderMethod = NewMethod(PublishedDataSetsNodeIds.PlaceholderAddDataSetFolder);
                StatusVariable = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(17406u),
                    BrowseName = new QualifiedName("State")
                };
                PublishSubscribeObject = new BaseObjectState(null)
                {
                    NodeId = ObjectIds.PublishSubscribe,
                    BrowseName = new QualifiedName("PublishSubscribe")
                };
                if (materializePublishedDataSets)
                {
                    var publishSubscribe = new PublishSubscribeState(null)
                    {
                        NodeId = ObjectIds.PublishSubscribe,
                        BrowseName = new QualifiedName("PublishSubscribe")
                    };
                    publishSubscribe.CreateOrReplacePublishedDataSets(
                        Context,
                        new DataSetFolderState(publishSubscribe)
                        {
                            NodeId = ObjectIds.PublishSubscribe_PublishedDataSets,
                            BrowseName = new QualifiedName("PublishedDataSets")
                        },
                        assignInstanceNodeIds: false);
                    publishSubscribe.AddPubSubConfiguration(
                        Context,
                        new NodeId("pubsub:configuration", 1));
                    PublishSubscribeObject = publishSubscribe;
                }
                PublishedDataSetsObject = new BaseObjectState(PublishSubscribeObject)
                {
                    NodeId = ObjectIds.PublishSubscribe_PublishedDataSets,
                    BrowseName = new QualifiedName("PublishedDataSets")
                };
                DataSetFolderPlaceholderObject = new BaseObjectState(null)
                {
                    NodeId = ObjectIds.DataSetFolderType_DataSetFolderName_Placeholder,
                    BrowseName = new QualifiedName("<DataSetFolderName>")
                };
                SecurityGroupsObject = new BaseObjectState(PublishSubscribeObject)
                {
                    NodeId = new NodeId(15443u),
                    BrowseName = new QualifiedName("SecurityGroups")
                };
                KeyPushTargetsObject = new BaseObjectState(PublishSubscribeObject)
                {
                    NodeId = new NodeId(25440u),
                    BrowseName = new QualifiedName("KeyPushTargets")
                };

                var diagnosticsNm = new Mock<IServerNodeManager>();
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17407u))).Returns(EnableMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17408u))).Returns(DisableMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17364u))).Returns(SetSecurityKeysMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17366u))).Returns(AddConnectionMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17369u))).Returns(RemoveConnectionMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15215u))).Returns(GetSecurityKeysMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15440u))).Returns(GetSecurityGroupMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15444u))).Returns(AddSecurityGroupMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15447u))).Returns(RemoveSecurityGroupMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(25441u))).Returns(AddPushTargetMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(25444u))).Returns(RemovePushTargetMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.AddDataSetFolder))).Returns(AddDataSetFolderMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.RemoveDataSetFolder))).Returns(RemoveDataSetFolderMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItems)))
                    .Returns(AddPublishedDataItemsMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.AddPublishedEvents)))
                    .Returns(AddPublishedEventsMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.AddPublishedDataItemsTemplate)))
                    .Returns(AddPublishedDataItemsTemplateMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.RemovePublishedDataSet)))
                    .Returns(RemovePublishedDataSetMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.PlaceholderAddPublishedDataItems)))
                    .Returns(PlaceholderAddPublishedDataItemsMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.PlaceholderAddDataSetFolder)))
                    .Returns(PlaceholderAddDataSetFolderMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseVariableState>(new NodeId(17406u))).Returns(StatusVariable);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseVariableState>(It.IsAny<NodeId>()))
                    .Returns((NodeId id) => id == new NodeId(17406u) ? StatusVariable : null!);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(ObjectIds.PublishSubscribe))
                    .Returns(PublishSubscribeObject);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(ObjectIds.PublishSubscribe_PublishedDataSets))
                    .Returns(PublishedDataSetsObject);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(
                        ObjectIds.DataSetFolderType_DataSetFolderName_Placeholder))
                    .Returns(DataSetFolderPlaceholderObject);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(new NodeId(15443u)))
                    .Returns(SecurityGroupsObject);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(new NodeId(25440u)))
                    .Returns(KeyPushTargetsObject);
                if (materializePublishedDataSets)
                {
                    RegisterNode(EnableMethod);
                    RegisterNode(DisableMethod);
                    RegisterNode(SetSecurityKeysMethod);
                    RegisterNode(AddConnectionMethod);
                    RegisterNode(RemoveConnectionMethod);
                    var diagnosticsEditor = new Mock<IAddressSpaceEditor>();
                    diagnosticsEditor.Setup(m => m.AddNode(It.IsAny<NodeState>(), It.IsAny<AddNodeOptions?>()))
                        .Returns((NodeState node, AddNodeOptions? _) =>
                        {
                            RegisterNode(node);
                            return node;
                        });
                    diagnosticsNm.SetupGet(m => m.AddressSpace).Returns(diagnosticsEditor.Object);
                    diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(It.IsAny<NodeId>()))
                        .Returns((NodeId nodeId) => FindRegisteredNode<MethodState>(nodeId)!);
                }
                // The PubSub nodes are added under parents of the diagnostics manager; the
                // address space editor publishes the parent's reference through the master,
                // which resolves those parents to the diagnostics manager.
                mockMaster.Setup(m => m.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns((NodeId nodeId, CancellationToken _) =>
                    {
                        NodeState? owned = FindDiagnosticsNode(nodeId);
                        return new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(owned is null
                            ? (null, null)
                            : (new NodeHandle(nodeId, owned), diagnosticsNm.Object));
                    });
                MockServer.Setup(s => s.ServerNodeManager).Returns(diagnosticsNm.Object);

                Application = new PubSubApplicationBuilder(NUnitTelemetryContext.Create())
                    .WithApplicationId("test-nodemanager")
                    .UseConfiguration(new PubSubConfigurationDataType
                    {
                        Connections = [],
                        PublishedDataSets = []
                    })
                    .UseAllStandardEncoders()
                    .AddTransportFactory(new StubTransportFactory())
                    .Build();

                SksServer = new InMemoryPubSubKeyServiceServer();

                Options = new PubSubServerOptions();
                configure?.Invoke(Options);

                Manager = new PubSubNodeManager(
                    MockServer.Object.AsNodeProviderContext(),
                    Configuration,
                    Application,
                    includeSks ? keyService ?? SksServer : null,
                    Options,
                    telemetry,
                    pushKeyProviders: pushProvider is null ? null : [pushProvider]);
            }

            public Mock<IServerInternal> MockServer { get; }
            public NamespaceTable NamespaceTable { get; }
            public ApplicationConfiguration Configuration { get; }
            public IPubSubApplication Application { get; }
            public InMemoryPubSubKeyServiceServer SksServer { get; }
            public PubSubServerOptions Options { get; }
            public PubSubNodeManager Manager { get; }
            public MethodState EnableMethod { get; }
            public MethodState DisableMethod { get; }
            public MethodState SetSecurityKeysMethod { get; }
            public MethodState AddConnectionMethod { get; }
            public MethodState RemoveConnectionMethod { get; }
            public MethodState GetSecurityKeysMethod { get; }
            public MethodState GetSecurityGroupMethod { get; }
            public MethodState AddSecurityGroupMethod { get; }
            public MethodState RemoveSecurityGroupMethod { get; }
            public MethodState AddPushTargetMethod { get; }
            public MethodState RemovePushTargetMethod { get; }
            public MethodState AddDataSetFolderMethod { get; }
            public MethodState RemoveDataSetFolderMethod { get; }
            public MethodState AddPublishedDataItemsMethod { get; }
            public MethodState AddPublishedEventsMethod { get; }
            public MethodState AddPublishedDataItemsTemplateMethod { get; }
            public MethodState RemovePublishedDataSetMethod { get; }
            public MethodState PlaceholderAddPublishedDataItemsMethod { get; }
            public MethodState PlaceholderAddDataSetFolderMethod { get; }
            public BaseDataVariableState StatusVariable { get; }
            public BaseObjectState PublishSubscribeObject { get; }
            public BaseObjectState PublishedDataSetsObject { get; }
            public BaseObjectState DataSetFolderPlaceholderObject { get; }
            public BaseObjectState SecurityGroupsObject { get; }
            public BaseObjectState KeyPushTargetsObject { get; }
            public ServerSystemContext Context { get; }

            private NodeState? FindDiagnosticsNode(NodeId nodeId)
            {
                foreach (NodeState node in new NodeState[]
                {
                    PublishSubscribeObject,
                    PublishedDataSetsObject,
                    DataSetFolderPlaceholderObject,
                    SecurityGroupsObject,
                    KeyPushTargetsObject
                })
                {
                    if (node.NodeId == nodeId)
                    {
                        return node;
                    }
                }
                return FindRegisteredNode<NodeState>(nodeId);
            }

            public T? FindRegisteredNode<T>(NodeId nodeId) where T : NodeState
            {
                return m_registeredNodes.TryGetValue(nodeId, out NodeState? node) ? node as T : null;
            }

            public void Dispose()
            {
                Manager.Dispose();
                (Application as IDisposable)?.Dispose();
                (Application as IAsyncDisposable)?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                m_queueFactory.Dispose();
            }

            private static MethodState NewMethod(uint nodeId)
            {
                return new MethodState(null)
                {
                    NodeId = new NodeId(nodeId),
                    BrowseName = new QualifiedName("M" + nodeId)
                };
            }

            private void RegisterNode(NodeState node)
            {
                m_registeredNodes[node.NodeId] = node;
                var children = new List<BaseInstanceState>();
                node.GetChildren(Context, children);
                foreach (BaseInstanceState child in children)
                {
                    RegisterNode(child);
                }
            }

            private readonly MonitoredItemQueueFactory m_queueFactory;
            private readonly Dictionary<NodeId, NodeState> m_registeredNodes = new();

            private sealed class StubTransportFactory : IPubSubTransportFactory
            {
                public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

                public IPubSubTransport Create(
                    PubSubConnectionDataType connection,
                    ITelemetryContext telemetry,
                    TimeProvider timeProvider)
                {
                    _ = connection;
                    _ = telemetry;
                    _ = timeProvider;
                    throw new NotSupportedException();
                }
            }
        }
    }
}
