// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CA2000
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies the permission check of the references a Browse returns: every check uses the current
    /// permissions of the target, the namespace and the user, and node managers and nodes that replace a
    /// part of the check are still asked.
    /// </summary>
    public partial class AsyncCustomNodeManagerTests
    {
        private static readonly NodeId s_browserRoleId = new("BrowsePermissionBrowser", 0);
        private static readonly NodeId s_otherRoleId = new("BrowsePermissionOther", 0);

        [Test]
        public async Task BrowseFollowsChangedRolePermissionsAsync([Values] bool applicationIdentity)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            setup.ApplicationIdentity = applicationIdentity;
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));

            target.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);

            target.RolePermissions = Roles(s_browserRoleId, PermissionType.Read);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);

            // changed in place, which no version or change mask reports.
            target.RolePermissions[0].Permissions |= (uint)PermissionType.Browse;
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));

            // the user role permissions only restrict.
            target.UserRolePermissions = Roles(s_browserRoleId, PermissionType.Read);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);

            target.UserRolePermissions = Roles(s_browserRoleId, PermissionType.Browse);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));
        }

        [Test]
        public async Task BrowseFollowsChangedUserRolesAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse);

            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));
            setup.GrantedRoles = [s_otherRoleId];
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);
            setup.GrantedRoles = [];
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);
            setup.GrantedRoles = [s_otherRoleId, s_browserRoleId];
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));
        }

        [Test]
        public async Task BrowseFollowsChangedNamespaceDefaultsAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            // the defaults also apply to the browsed node.
            setup.Parent.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse);
            var metadata = new NamespaceMetadataState(null);
            metadata.AddDefaultRolePermissions(setup.Manager.SystemContext);
            NamespaceMetadataNode? node = NamespaceMetadataNode.From(metadata);
            var configuration = new Mock<INamespaceMetadataService>();
            configuration.As<INamespaceMetadataSnapshot>()
                .Setup(value => value.TryGetNamespaceMetadataState(It.IsAny<ushort>(), out node))
                .Returns(true);
            configuration
                .Setup(value => value.GetNamespaceMetadataStateAsync(It.IsAny<ushort>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NamespaceMetadataState?>(metadata));
            m_mockServer.Setup(server => server.NamespaceMetadata).Returns(configuration.Object);

            metadata.DefaultRolePermissions!.Value = Roles(s_browserRoleId, PermissionType.Browse);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));

            metadata.DefaultRolePermissions!.Value = Roles(s_otherRoleId, PermissionType.Browse);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);

            // permissions of the node replace the defaults.
            target.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));
        }

        /// <summary>
        /// The permissions of the node may change while the namespace defaults are looked up: a role list
        /// from before the change must not be combined with a user role list from after it.
        /// </summary>
        [Test]
        public async Task RoleCheckDoesNotMixPermissionsFromBeforeAndAfterTheDefaultLookupAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse);
            target.UserRolePermissions = Roles(s_browserRoleId, PermissionType.Read);
            var lookup = new TaskCompletionSource<NamespaceMetadataState?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var configuration = new Mock<INamespaceMetadataService>();
            configuration
                .Setup(value => value.GetNamespaceMetadataStateAsync(It.IsAny<ushort>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NamespaceMetadataState?>(lookup.Task));
            m_mockServer.Setup(server => server.NamespaceMetadata).Returns(configuration.Object);

            using OperationContext context = setup.CreateContext();
            Task<ServiceResult> check = setup.Manager
                .ValidateRolePermissionsAsync(context, target.NodeId, PermissionType.Browse).AsTask();
            Assert.That(check.IsCompleted, Is.False, "The lookup must suspend the check.");

            // neither the permissions before, between nor after these changes grant Browse.
            target.RolePermissions = Roles(s_browserRoleId, PermissionType.Read);
            target.UserRolePermissions[0].Permissions = (uint)PermissionType.Browse;
            lookup.SetResult(null);

            ServiceResult result = await check.ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// The identity of the application may change the permissions of the node when it is asked for the
        /// roles of the user.
        /// </summary>
        [Test]
        public async Task RoleCheckDoesNotMixPermissionsFromBeforeAndAfterTheRoleLookupAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse);
            target.UserRolePermissions = Roles(s_browserRoleId, PermissionType.Read);
            setup.ApplicationIdentity = true;
            using OperationContext context = setup.CreateContext();
            int lookups = 0;
            setup.RolesRequested = () =>
            {
                // neither the permissions before, between nor after these changes grant Browse.
                lookups++;
                target.RolePermissions = Roles(s_browserRoleId, PermissionType.Read);
                target.UserRolePermissions[0].Permissions = (uint)PermissionType.Browse;
            };

            ServiceResult result = await setup.Manager
                .ValidateRolePermissionsAsync(context, target.NodeId, PermissionType.Browse).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(lookups, Is.EqualTo(1));
        }

        /// <summary>
        /// A permission callback may revoke a role of the user: the check uses the roles after it.
        /// </summary>
        [Test]
        public async Task RoleCheckUsesTheRolesAfterThePermissionCallbacksAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.OnReadRolePermissions =
                (ISystemContext _, NodeState _, ref ArrayOf<RolePermissionType> value) =>
                {
                    setup.GrantedRoles = [s_otherRoleId];
                    value = Roles(s_browserRoleId, PermissionType.Browse);
                    return ServiceResult.Good;
                };

            setup.ApplicationIdentity = true;
            using OperationContext context = setup.CreateContext();
            int lookups = 0;
            setup.RolesRequested = () => lookups++;
            ServiceResult result = await setup.Manager
                .ValidateRolePermissionsAsync(context, target.NodeId, PermissionType.Browse).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(lookups, Is.EqualTo(1));
        }

        /// <summary>
        /// A permission callback may tighten a namespace default that reports no change. A Browse remembers
        /// the defaults it read, so it must not read them before the callback.
        /// </summary>
        [Test]
        public async Task RoleCheckReadsTheDefaultsAfterThePermissionCallbacksAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            NodeId grantedRole = s_browserRoleId;
            var metadata = new NamespaceMetadataState(null);
            metadata.AddDefaultRolePermissions(setup.Manager.SystemContext);
            metadata.DefaultRolePermissions!.ValueSource = VariableValueSource.Callback(
                (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = Variant.FromStructure(Roles(grantedRole, PermissionType.Browse));
                    return ServiceResult.Good;
                });
            var configuration = new Mock<INamespaceMetadataService>();
            configuration
                .Setup(value => value.GetNamespaceMetadataStateAsync(It.IsAny<ushort>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NamespaceMetadataState?>(metadata));
            m_mockServer.Setup(server => server.NamespaceMetadata).Returns(configuration.Object);
            target.OnReadRolePermissions =
                (ISystemContext _, NodeState _, ref ArrayOf<RolePermissionType> value) =>
                {
                    grantedRole = s_otherRoleId;
                    value = default;
                    return ServiceResult.Good;
                };

            var identity = new Mock<IUserIdentity>();
            identity.Setup(value => value.GrantedRoleIds).Returns([s_browserRoleId]);
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.Browse, RequestLifetime.None, identity.Object);
            ServiceResult result = await setup.Manager
                .ValidateRolePermissionsAsync(context, target.NodeId, PermissionType.Browse).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// The reverse order: defaults from before a change must not be used for a node that lost its own
        /// permissions after it.
        /// </summary>
        [Test]
        public async Task RoleCheckDoesNotUseDefaultsThatChangedBeforeTheNodeWasReadAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
            var granting = new NamespaceMetadataState(null);
            granting.AddDefaultRolePermissions(setup.Manager.SystemContext);
            granting.DefaultRolePermissions!.Value = Roles(s_browserRoleId, PermissionType.Browse);
            var denying = new NamespaceMetadataState(null);
            denying.AddDefaultRolePermissions(setup.Manager.SystemContext);
            denying.DefaultRolePermissions!.Value = Roles(s_otherRoleId, PermissionType.Browse);
            int lookups = 0;
            var configuration = new Mock<INamespaceMetadataService>();
            configuration
                .Setup(value => value.GetNamespaceMetadataStateAsync(It.IsAny<ushort>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    if (++lookups > 1)
                    {
                        return new ValueTask<NamespaceMetadataState?>(denying);
                    }

                    // the defaults are tightened before the node gives up its own permissions.
                    NamespaceDefaultPermissionReader.Invalidate();
                    target.RolePermissions = default;
                    return new ValueTask<NamespaceMetadataState?>(granting);
                });
            m_mockServer.Setup(server => server.NamespaceMetadata).Returns(configuration.Object);

            using OperationContext context = setup.CreateContext();
            ServiceResult result = await setup.Manager
                .ValidateRolePermissionsAsync(context, target.NodeId, PermissionType.Browse).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// The identity of the application may loosen the node and tighten a namespace default that reports
        /// no change, directly or from a permission callback it installs: no policy in effect at any time
        /// grants Browse.
        /// </summary>
        [Test]
        public async Task RoleCheckDoesNotCombineDefaultsWithANodeTheIdentityChangedAsync(
            [Values] bool installsCallback)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
            NodeId grantedRole = s_browserRoleId;
            var metadata = new NamespaceMetadataState(null);
            metadata.AddDefaultRolePermissions(setup.Manager.SystemContext);
            metadata.DefaultRolePermissions!.ValueSource = VariableValueSource.Callback(
                (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = Variant.FromStructure(Roles(grantedRole, PermissionType.Browse));
                    return ServiceResult.Good;
                });
            var configuration = new Mock<INamespaceMetadataService>();
            configuration
                .Setup(value => value.GetNamespaceMetadataStateAsync(It.IsAny<ushort>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NamespaceMetadataState?>(metadata));
            m_mockServer.Setup(server => server.NamespaceMetadata).Returns(configuration.Object);
            setup.ApplicationIdentity = true;
            using OperationContext context = setup.CreateContext();
            setup.RolesRequested = () =>
            {
                if (installsCallback)
                {
                    target.OnReadRolePermissions =
                        (ISystemContext _, NodeState _, ref ArrayOf<RolePermissionType> value) =>
                        {
                            grantedRole = s_otherRoleId;
                            value = default;
                            return ServiceResult.Good;
                        };
                    return;
                }
                grantedRole = s_otherRoleId;
                target.RolePermissions = default;
            };

            ServiceResult result = await setup.Manager
                .ValidateRolePermissionsAsync(context, target.NodeId, PermissionType.Browse).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// Node metadata of a caller can hold the live entries of a node. The identity of the application
        /// takes Browse from the role permissions and adds it to the user role permissions: neither state
        /// grants Browse.
        /// </summary>
        [Test]
        public async Task RoleCheckDoesNotMixAliasedMetadataTheIdentityChangesAsync(
            [Values(0, 20)] int otherEntries,
            [Values] bool namespaceDefaults)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            RolePermissionType[] roles = CreateEntries(PermissionType.Browse);
            RolePermissionType[] userRoles = CreateEntries(PermissionType.Read);
            var metadata = new NodeMetadata(null, new NodeId("Target", 2));
            if (namespaceDefaults)
            {
                metadata.DefaultRolePermissions = roles;
                metadata.DefaultUserRolePermissions = userRoles;
            }
            else
            {
                metadata.RolePermissions = roles;
                metadata.UserRolePermissions = userRoles;
            }
            setup.ApplicationIdentity = true;
            using OperationContext context = setup.CreateContext();
            int lookups = 0;
            setup.RolesRequested = () =>
            {
                lookups++;
                metadata.RolePermissions = Roles(s_browserRoleId, PermissionType.Read);
                userRoles[^1].Permissions = (uint)PermissionType.Browse;
            };

            ServiceResult result = NodeManagerRequestValidation.ValidateRolePermissions(
                context, metadata, PermissionType.Browse);

            Assert.That(lookups, Is.GreaterThan(0));
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

            RolePermissionType[] CreateEntries(PermissionType permissions)
            {
                return
                [
                    .. Enumerable.Range(1, otherEntries).Select(id => new RolePermissionType
                    {
                        RoleId = new NodeId((uint)id, 7),
                        Permissions = (uint)PermissionType.Browse
                    }),
                    new RolePermissionType { RoleId = s_browserRoleId, Permissions = (uint)permissions }
                ];
            }
        }

#if NET6_0_OR_GREATER
        /// <summary>
        /// A check that runs no code of the application does not copy the permissions of the node.
        /// </summary>
        [Test]
        [NonParallelizable] // other tests invalidate the remembered defaults of the whole process
        public async Task RoleCheckOfARoleBasedIdentityDoesNotCopyThePermissionsAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Enumerable.Range(1, 5000)
                .Select(id => new RolePermissionType
                {
                    RoleId = id == 5000 ? s_browserRoleId : new NodeId((uint)id),
                    Permissions = (uint)PermissionType.Browse
                })
                .ToArray();
            using OperationContext context = setup.CreateContext();

            // the first check of a request may look up the namespace defaults.
            Measure();
            Assert.That(Measure(), Is.LessThan(5000 * 8));

            long Measure()
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                ValueTask<ServiceResult> check = setup.Manager.ValidateRolePermissionsAsync(
                    context, target.NodeId, PermissionType.Browse);
                Assert.That(check.IsCompletedSuccessfully, Is.True);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.That(ServiceResult.IsGood(check.Result), Is.True);
                return allocated;
            }
        }
#endif

        [Test]
        public async Task BrowseDoesNotReserveRoomForEveryRejectedReferenceAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            for (int ii = 0; ii < 3000; ii++)
            {
                await setup.AddTargetAsync(FormattableString.Invariant($"Target{ii}")).ConfigureAwait(false);
            }
            var continuationPoint = new ContinuationPoint
            {
                NodeToBrowse = new NodeHandle(setup.Parent.NodeId, setup.Parent),
                Manager = setup.Manager,
                View = new ViewDescription(),
                BrowseDirection = BrowseDirection.Forward,
                IncludeSubtypes = true,
                // rejects every target.
                NodeClassMask = (uint)NodeClass.Method,
                ResultMask = BrowseResultMask.All
            };
            var references = new List<ReferenceDescription>();

            using OperationContext context = setup.CreateContext();
            await setup.Manager.BrowseAsync(context, continuationPoint, references).ConfigureAwait(false);

            Assert.That(references, Is.Empty);
            Assert.That(references.Capacity, Is.InRange(1, 1024));
        }

        [Test]
        public async Task BrowseUsesPermissionCallbacksOfTheTargetAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse);

            target.OnReadRolePermissions = Deny;
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);
            target.OnReadRolePermissions = null;
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));

            target.OnReadUserRolePermissions = Deny;
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);

            static ServiceResult Deny(
                ISystemContext context, NodeState node, ref ArrayOf<RolePermissionType> value)
            {
                value = Roles(s_otherRoleId, PermissionType.Browse);
                return ServiceResult.Good;
            }
        }

        [Test]
        public async Task BrowseUsesOverriddenAttributeReadsOfTheTargetAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            await setup.AddTargetAsync("Target").ConfigureAwait(false);
            await setup.AddTargetAsync("Hidden", new RestrictedObjectState()).ConfigureAwait(false);

            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));
        }

        [Test]
        public async Task BrowseAsksNodeManagerThatOverridesTheRoleCheckAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync(
                new DenyingNodeManager(m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri))
                .ConfigureAwait(false);
            await setup.AddTargetAsync("Target").ConfigureAwait(false);
            BaseObjectState hidden = await setup.AddTargetAsync("Hidden").ConfigureAwait(false);

            ((DenyingNodeManager)setup.Manager).DeniedNodeId = hidden.NodeId;
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));
        }

        [Test]
        public async Task BrowseDescribesTargetsOfAnotherNodeManagerAsync([Values] bool suppliesMetadata)
        {
            const string uri = "http://opcfoundation.org/UA/BrowsePermissions/Other";
            using TestableAsyncCustomNodeManager other = suppliesMetadata
                ? new MetadataNodeManager(m_mockServer.Object, m_configuration, m_mockLogger.Object, uri)
                : new TestableAsyncCustomNodeManager(m_mockServer.Object, m_configuration, m_mockLogger.Object, uri);
            await using BrowseSetup setup = await CreateBrowseSetupAsync(others: other).ConfigureAwait(false);
            var target = new BaseObjectState(null)
            {
                NodeId = new NodeId("Target", other.NamespaceIndex),
                BrowseName = new QualifiedName("Target", other.NamespaceIndex)
            };
            await other.AddNodeAsync(other.SystemContext, default, target).ConfigureAwait(false);
            setup.Parent.AddReference(ReferenceTypeIds.HasComponent, false, target.NodeId);

            Assert.That(
                await setup.BrowseAsync().ConfigureAwait(false),
                Is.EqualTo(suppliesMetadata ? s_suppliedOnly : s_targetOnly));

            target.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// A node override comes before a custom handle lookup that still returns the replaced node.
        /// </summary>
        [Test]
        public async Task BrowseUsesTheNodeOverrideInsteadOfTheCustomLookupAsync()
        {
            var targetId = new NodeId("Target", m_mockServer.Object.NamespaceUris.GetIndexOrAppend(m_testNamespaceUri));
            using var other = new OverridingNodeManager(
                m_mockServer.Object,
                m_configuration,
                m_mockLogger.Object,
                targetId,
                "http://opcfoundation.org/UA/BrowsePermissions/Override",
                m_testNamespaceUri);
            await using BrowseSetup setup = await CreateBrowseSetupAsync(others: other).ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            Assert.That(target.NodeId, Is.EqualTo(targetId));
            var replacement = new BaseObjectState(null)
            {
                NodeId = targetId,
                BrowseName = new QualifiedName("Replacement", targetId.NamespaceIndex)
            };
            await other.AddNodeAsync(other.SystemContext, default, replacement).ConfigureAwait(false);
            var lookup = new Mock<INodeManagerHandleLookup>();
            lookup
                .Setup(value => value.GetManagerHandleAsync(
                    It.IsAny<OperationContext?>(), It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(async (OperationContext? _, NodeId nodeId, CancellationToken ct) =>
                    (await setup.Manager.GetManagerHandleAsync(nodeId, ct).ConfigureAwait(false), setup.Manager));
            setup.Master.SetHandleLookup(lookup.Object);

            // the metadata and then the permissions are those of the replacement.
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_replacementOnly));

            replacement.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [NonParallelizableCases] // other tests invalidate the remembered defaults of the whole process
        public async Task ConfigurationGrantVerdictsMatchTheAdvertisedPermissionsAsync(
            [Values(PermissionType.Browse, PermissionType.Call, PermissionType.Read)] PermissionType requested,
            [Values] bool explicitPermissions,
            [Values] bool restrictedForUser,
            [Values] bool originalCallback)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            if (explicitPermissions)
            {
                target.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse | PermissionType.Read);
            }
            if (restrictedForUser)
            {
                target.UserRolePermissions = Roles(ObjectIds.WellKnownRole_SecurityAdmin, PermissionType.Browse);
            }
            if (originalCallback)
            {
                target.OnReadRolePermissions =
                    static (ISystemContext _, NodeState _, ref ArrayOf<RolePermissionType> _) => ServiceResult.Good;
            }
            AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(setup.Manager, target);

            foreach (NodeId role in new[] { s_browserRoleId, s_otherRoleId, ObjectIds.WellKnownRole_SecurityAdmin })
            {
                setup.GrantedRoles = [role];
                await AssertVerdictAsync().ConfigureAwait(false);
            }

            setup.Manager.RevokeSecurityAdminCallPermissions();
            await AssertVerdictAsync().ConfigureAwait(false);

            // the verdict of the check and of the permissions a client reads are the same.
            async Task AssertVerdictAsync()
            {
                using OperationContext context = setup.CreateContext();
                StatusCode actual = await GetStatusAsync(
                    () => setup.Manager.ValidateRolePermissionsAsync(context, target.NodeId, requested))
                    .ConfigureAwait(false);

                StatusCode expected = await GetStatusAsync(async () =>
                {
                    NodeMetadata? metadata = await setup.Manager.GetNodeMetadataAsync(
                        context, new NodeHandle(target.NodeId, target), BrowseResultMask.All).ConfigureAwait(false);
                    return NodeManagerRequestValidation.ValidateRolePermissions(
                        m_mockServer.Object, context, metadata, requested);
                }).ConfigureAwait(false);
                Assert.That(actual, Is.EqualTo(expected));
            }

            // permissions that cannot be read refuse the access with an exception.
            static async Task<StatusCode> GetStatusAsync(Func<ValueTask<ServiceResult>> check)
            {
                try
                {
                    return (await check().ConfigureAwait(false)).StatusCode;
                }
                catch (ServiceResultException exception)
                {
                    return exception.StatusCode;
                }
            }
        }

        [Test]
        [NonParallelizable] // other tests invalidate the remembered defaults of the whole process
        public async Task ConfigurationGrantEndsWithItsBindingAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
            setup.GrantedRoles = [ObjectIds.WellKnownRole_SecurityAdmin];
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);

            AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(setup.Manager, target);
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.EqualTo(s_targetOnly));
            Assert.That(target.RolePermissions.Count, Is.EqualTo(1), "The check must not change the node.");

            setup.Manager.RevokeSecurityAdminCallPermissions();
            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// Another server of the process, or a change of the Namespaces Object, can retire the namespace
        /// defaults while a Browse awaits them. A node with a configuration grant is checked against
        /// defaults that are awaited again; the reference must neither fail nor appear without the role.
        /// </summary>
        [Test]
        [NonParallelizableCases] // other tests invalidate the remembered defaults of the whole process
        public async Task BrowseAwaitsDefaultsThatAreRetiredDuringTheirLookupAsync([Values] bool hasRole)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(setup.Manager, target);
            setup.GrantedRoles = [hasRole ? s_browserRoleId : s_otherRoleId];
            setup.Parent.RolePermissions = Roles(setup.GrantedRoles[0], PermissionType.Browse);
            NamespaceMetadataState defaults = CreateBrowseDefaults(setup, s_browserRoleId);
            SetupNamespaceLookup(lookup =>
            {
                if (lookup <= 4)
                {
                    NamespaceDefaultPermissionReader.Invalidate();
                }
                return defaults;
            });

            Assert.That(await setup.BrowseAsync().ConfigureAwait(false), hasRole ? Is.EqualTo(s_targetOnly) : Is.Empty);
        }

        /// <summary>
        /// Every permission read of a node with a configuration grant awaits retired defaults again and
        /// refuses the access when they changed, cannot be read or the grant ended meanwhile.
        /// </summary>
        [Test]
        [NonParallelizableCases] // other tests invalidate the remembered defaults of the whole process
        public async Task PermissionReadAwaitsRetiredDefaultsAndFailsClosedAsync(
            [Values] PermissionRead read,
            [Values] SecondLookup secondLookup)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(setup.Manager, target);
            NamespaceMetadataState defaults = CreateBrowseDefaults(setup, s_browserRoleId);
            NamespaceMetadataState changed = CreateBrowseDefaults(setup, s_otherRoleId);
            SetupNamespaceLookup(lookup =>
            {
                if (lookup == 1)
                {
                    NamespaceDefaultPermissionReader.Invalidate();
                    return defaults;
                }
                switch (secondLookup)
                {
                    case SecondLookup.Changed:
                        return changed;
                    case SecondLookup.RetiredThenSame:
                    case SecondLookup.RetiredThenChanged:
                        if (lookup == 2)
                        {
                            NamespaceDefaultPermissionReader.Invalidate();
                            return defaults;
                        }
                        return secondLookup == SecondLookup.RetiredThenSame ? defaults : changed;
                    case SecondLookup.AlwaysRetired:
                        NamespaceDefaultPermissionReader.Invalidate();
                        return defaults;
                    case SecondLookup.Fails:
                        throw new InvalidOperationException("The metadata cannot be read.");
                    case SecondLookup.EndsGrant:
                        setup.Manager.RevokeSecurityAdminCallPermissions();
                        return defaults;
                    default:
                        return defaults;
                }
            });
            using OperationContext context = setup.CreateContext();
            var handle = new NodeHandle(target.NodeId, target);

            StatusCode status;
            try
            {
                status = await ReadAsync().ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                status = exception.StatusCode;
            }

            Assert.That(status, Is.EqualTo(secondLookup switch
            {
                SecondLookup.Same or SecondLookup.RetiredThenSame => StatusCodes.Good,
                SecondLookup.Fails => StatusCodes.BadInternalError,
                _ => StatusCodes.BadInvalidState
            }));

            async ValueTask<StatusCode> ReadAsync()
            {
                Dictionary<NodeId, Variant[]>? cache =
                    read is PermissionRead.CachedCheck or PermissionRead.CachedPermissionMetadata ? [] : null;
                NodeMetadata? metadata;
                switch (read)
                {
                    case PermissionRead.Check:
                    case PermissionRead.CachedCheck:
                        (bool handled, ServiceResult? result) = await setup.Manager.TryValidatePermissionsAsync(
                            context, handle, PermissionType.Browse, cache, true, null, false).ConfigureAwait(false);
                        Assert.That(handled, Is.True);
                        return result!.StatusCode;
                    case PermissionRead.NodeMetadata:
                        metadata = await setup.Manager.GetNodeMetadataAsync(
                            context, handle, BrowseResultMask.All).ConfigureAwait(false);
                        break;
                    default:
                        metadata = await setup.Manager.GetPermissionMetadataAsync(
                            context, handle, BrowseResultMask.All, cache!, true).ConfigureAwait(false);
                        break;
                }
                return NodeManagerRequestValidation.ValidateRolePermissions(
                    m_mockServer.Object, context, metadata, PermissionType.Browse).StatusCode;
            }
        }

        /// <summary>
        /// The node, its defaults and the roles of the user can change together while retired defaults are
        /// awaited: the check must not combine a policy from before the await with one from after it.
        /// </summary>
        [Test]
        [NonParallelizableCases] // other tests invalidate the remembered defaults of the whole process
        public async Task PermissionReadDoesNotCombinePoliciesAcrossTheAwaitedDefaultsAsync(
            [Values(PermissionRead.Check, PermissionRead.CachedCheck)] PermissionRead read,
            [Values] ConcurrentChange change)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(setup.Manager, target);
            const AccessRestrictionType restrictions =
                AccessRestrictionType.EncryptionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse;
            NamespaceMetadataState defaults = CreateBrowseDefaults(setup, s_otherRoleId);
            ArrayOf<RolePermissionType> livePermissions = Roles(s_otherRoleId, PermissionType.Browse);
            defaults.DefaultRolePermissions!.CopyPolicy = VariableCopyPolicy.Never;
            defaults.DefaultRolePermissions.Value = livePermissions;
            NamespaceMetadataState current = defaults;
            switch (change)
            {
                case ConcurrentChange.EditsRetiredDefaults:
                    current = CreateBrowseDefaults(setup, s_otherRoleId);
                    break;
                case ConcurrentChange.MovesRestrictionToNode:
                    setup.GrantedRoles = [s_otherRoleId];
                    defaults.AddDefaultAccessRestrictions(setup.Manager.SystemContext);
                    defaults.DefaultAccessRestrictions!.Value = (ushort)restrictions;
                    break;
                default:
                    setup.ApplicationIdentity = true;
                    setup.GrantedRoles = [s_otherRoleId];
                    target.RolePermissions = Roles(s_browserRoleId, PermissionType.Browse);
                    break;
            }
            SetupNamespaceLookup(lookup =>
            {
                if (lookup == 1)
                {
                    NamespaceDefaultPermissionReader.Invalidate();
                    return defaults;
                }
                switch (change)
                {
                    case ConcurrentChange.EditsRetiredDefaults:
                        livePermissions[0].RoleId = s_browserRoleId;
                        break;
                    case ConcurrentChange.MovesRestrictionToNode:
                        target.AccessRestrictions = restrictions;
                        break;
                    default:
                        target.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
                        setup.GrantedRoles = [s_browserRoleId];
                        break;
                }
                return current;
            });
            using OperationContext context = setup.CreateContext();

            (bool handled, ServiceResult? result) = await setup.Manager.TryValidatePermissionsAsync(
                context, new NodeHandle(target.NodeId, target), PermissionType.Browse,
                read == PermissionRead.CachedCheck ? [] : null, true, null, true).ConfigureAwait(false);

            Assert.That(handled, Is.True);
            Assert.That(result!.StatusCode, Is.EqualTo(change == ConcurrentChange.MovesRestrictionToNode
                ? StatusCodes.BadSecurityModeInsufficient
                : StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// A read that started without a grant must not use the permissions of one a callback installs.
        /// </summary>
        [Test]
        public async Task PermissionReadRejectsAGrantInstalledDuringItAsync()
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            BaseObjectState target = await setup.AddTargetAsync("Target").ConfigureAwait(false);
            target.OnReadRolePermissions =
                (ISystemContext _, NodeState _, ref ArrayOf<RolePermissionType> _) => ServiceResult.Good;
            AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(setup.Manager, target);
            setup.Manager.RevokeSecurityAdminCallPermissions();
            target.OnReadAccessRestrictions =
                (ISystemContext _, NodeState _, ref AccessRestrictionType? value) =>
                {
                    value = AccessRestrictionType.None;
                    AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(setup.Manager, target);
                    return ServiceResult.Good;
                };
            NamespaceMetadataState defaults = CreateBrowseDefaults(setup, s_browserRoleId);
            SetupNamespaceLookup(_ => defaults);
            using OperationContext context = setup.CreateContext();

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await setup.Manager.TryValidatePermissionsAsync(
                    context, new NodeHandle(target.NodeId, target), PermissionType.Browse,
                    null, true, null, false).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error?.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        /// <summary>
        /// A policy change that happens while retired defaults are awaited.
        /// </summary>
        public enum ConcurrentChange
        {
            EditsRetiredDefaults,
            MovesRestrictionToNode,
            SwapsRoles
        }

        /// <summary>
        /// The paths that read the permissions of a node.
        /// </summary>
        public enum PermissionRead
        {
            Check,
            CachedCheck,
            NodeMetadata,
            PermissionMetadata,
            CachedPermissionMetadata
        }

        /// <summary>
        /// The outcome of the lookup that follows a retirement of the namespace defaults.
        /// </summary>
        public enum SecondLookup
        {
            Same,
            Changed,
            Fails,
            EndsGrant,
            RetiredThenSame,
            RetiredThenChanged,
            AlwaysRetired
        }

        private static NamespaceMetadataState CreateBrowseDefaults(BrowseSetup setup, NodeId roleId)
        {
            var metadata = new NamespaceMetadataState(null);
            metadata.AddDefaultRolePermissions(setup.Manager.SystemContext);
            metadata.DefaultRolePermissions!.Value = Roles(roleId, PermissionType.Browse);
            return metadata;
        }

        /// <summary>
        /// Supplies the namespace metadata of every lookup, which is numbered from one. The service only has
        /// asynchronous lookups, like a registry that must resolve its references again.
        /// </summary>
        private void SetupNamespaceLookup(Func<int, NamespaceMetadataState> lookup)
        {
            int lookups = 0;
            var service = new Mock<INamespaceMetadataService>();
            service
                .Setup(value => value.GetNamespaceMetadataStateAsync(It.IsAny<ushort>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NamespaceMetadataState?>(lookup(++lookups)));
            m_mockServer.Setup(server => server.NamespaceMetadata).Returns(service.Object);
        }

        [Test]
        public async Task BrowseKeepsReferenceOrderAcrossContinuationPointsAsync([Values(0u, 1u, 7u, 100u)] uint pageSize)
        {
            await using BrowseSetup setup = await CreateBrowseSetupAsync().ConfigureAwait(false);
            var expected = new List<string>();
            for (int ii = 0; ii < 90; ii++)
            {
                BaseObjectState target = await setup.AddTargetAsync(FormattableString.Invariant($"Target{ii}"))
                    .ConfigureAwait(false);
                if (ii % 3 == 0)
                {
                    target.RolePermissions = Roles(s_otherRoleId, PermissionType.Browse);
                    continue;
                }
                expected.Add(target.BrowseName.Name!);
            }

            Assert.That(await setup.BrowseAsync(pageSize).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// Compares the role check with the definition it implements, for random role lists with roles
        /// named more than once and with either list missing. Long lists with many roles, and identities of
        /// the application, use a lookup.
        /// </summary>
        [Test]
        public void RoleCheckCombinesEntriesPerRoleAndIntersectsUserPermissions(
            [Values] bool longLists,
            [Values] bool applicationIdentity)
        {
            NodeId[] roles = Enumerable.Range(1, longLists ? 24 : 4).Select(id => new NodeId((uint)id)).ToArray();
            var random = new Random(4779);
            int granted = 0;
            const int rounds = 5000;
            for (int round = 0; round < rounds; round++)
            {
                ArrayOf<RolePermissionType> rolePermissions = CreateList();
                ArrayOf<RolePermissionType> userRolePermissions = CreateList();
                var requested = (PermissionType)random.Next(1, 8);
                ArrayOf<NodeId> userRoles = roles.Where(_ => random.Next(2) == 0).ToArray().ToArrayOf();
                var identity = new Mock<IUserIdentity>();
                identity.Setup(value => value.GrantedRoleIds).Returns(userRoles);
                using var context = new OperationContext(
                    new RequestHeader(),
                    null,
                    RequestType.Browse,
                    RequestLifetime.None,
                    applicationIdentity
                        ? identity.Object
                        : new RoleBasedIdentity(identity.Object, [], new NamespaceTable()));

                bool expected = rolePermissions.IsEmpty && userRolePermissions.IsEmpty;
                if (!expected)
                {
                    uint permissions = 0;
                    foreach (NodeId role in userRoles.ToList())
                    {
                        permissions |= (rolePermissions.IsEmpty ? uint.MaxValue : Combine(rolePermissions, role)) &
                            (userRolePermissions.IsEmpty ? uint.MaxValue : Combine(userRolePermissions, role));
                    }
                    expected = (permissions & (uint)requested) == (uint)requested;
                }

                ServiceResult result = NodeManagerRequestValidation.ValidateRolePermissions(
                    context,
                    new NodeMetadata(null, new NodeId(1, 1))
                    {
                        RolePermissions = rolePermissions,
                        UserRolePermissions = userRolePermissions
                    },
                    requested);
                Assert.That(ServiceResult.IsGood(result), Is.EqualTo(expected), "round " + round);
                granted += expected ? 1 : 0;
            }
            Assert.That(granted, Is.InRange(rounds / 10, rounds * 9 / 10), "The rounds must cover both verdicts.");

            ArrayOf<RolePermissionType> CreateList()
            {
                int length = longLists && random.Next(4) != 0 ? random.Next(10, 40) : random.Next(5);
                var list = new RolePermissionType[length];
                for (int ii = 0; ii < list.Length; ii++)
                {
                    list[ii] = new RolePermissionType
                    {
                        RoleId = roles[random.Next(roles.Length)],
                        // few permissions per entry, or long lists would nearly always grant.
                        Permissions = longLists && random.Next(3) != 0 ? 0 : (uint)random.Next(8)
                    };
                }
                return list;
            }

            static uint Combine(ArrayOf<RolePermissionType> list, NodeId role)
            {
                return list.ToList().Where(entry => entry.RoleId == role)
                    .Aggregate(0u, (permissions, entry) => permissions | entry.Permissions);
            }
        }

        private static readonly string[] s_targetOnly = ["Target"];
        private static readonly string[] s_suppliedOnly = ["Supplied"];
        private static readonly string[] s_replacementOnly = ["Replacement"];

        private static ArrayOf<RolePermissionType> Roles(NodeId roleId, PermissionType permissions)
        {
            return [new RolePermissionType { RoleId = roleId, Permissions = (uint)permissions }];
        }

        private async Task<BrowseSetup> CreateBrowseSetupAsync(
            TestableAsyncCustomNodeManager? manager = null, params IAsyncNodeManager[] others)
        {
            // the system contexts share the type table of the server.
            TypeTable typeTree = m_mockServer.Object.TypeTree;
            typeTree.AddSubtype(ReferenceTypeIds.References, NodeId.Null);
            typeTree.AddSubtype(ReferenceTypeIds.HierarchicalReferences, ReferenceTypeIds.References);
            typeTree.AddSubtype(ReferenceTypeIds.HasComponent, ReferenceTypeIds.HierarchicalReferences);
            manager ??= new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            MasterNodeManager master = CreateDispatcher(manager, others);

            var parent = new BaseObjectState(null)
            {
                NodeId = new NodeId("Parent", manager.NamespaceIndex),
                BrowseName = new QualifiedName("Parent", manager.NamespaceIndex)
            };
            await manager.AddNodeAsync(manager.SystemContext, default, parent).ConfigureAwait(false);
            return new BrowseSetup(master, manager, parent);
        }

        /// <summary>
        /// Browses the children of one node as a client whose roles the test selects.
        /// </summary>
        private sealed class BrowseSetup : IAsyncDisposable
        {
            public BrowseSetup(
                MasterNodeManager master, TestableAsyncCustomNodeManager manager, BaseObjectState parent)
            {
                m_master = master;
                Manager = manager;
                m_parent = parent;
                var identity = new Mock<IUserIdentity>();
                identity.Setup(value => value.GrantedRoleIds).Returns(() =>
                {
                    RolesRequested?.Invoke();
                    return GrantedRoles;
                });
                m_session.Setup(value => value.Id).Returns(new NodeId("BrowsePermissionSession", 0));
                m_session.Setup(value => value.EffectiveIdentity).Returns(GetIdentity);
                m_session.Setup(value => value.Identity).Returns(GetIdentity);
                m_session.Setup(value => value.PreferredLocales).Returns([]);
                m_session.Setup(value => value.ContinuationPoints).Returns(
                    new SessionContinuationPoints(() => new NodeId(99, 1), 10, 10, null));

                IUserIdentity GetIdentity()
                {
                    return ApplicationIdentity
                        ? identity.Object
                        : new RoleBasedIdentity(identity.Object, [], new NamespaceTable());
                }
            }

            public TestableAsyncCustomNodeManager Manager { get; }

            public MasterNodeManager Master => m_master;

            public BaseObjectState Parent => m_parent;

            public ArrayOf<NodeId> GrantedRoles { get; set; } = [s_browserRoleId];

            /// <summary>
            /// Whether the user has an identity type of the application instead of a role based identity.
            /// </summary>
            public bool ApplicationIdentity { get; set; }

            /// <summary>
            /// Runs when an identity of the application is asked for its roles.
            /// </summary>
            public Action? RolesRequested { get; set; }

            public OperationContext CreateContext()
            {
                return new OperationContext(
                    new RequestHeader(), null!, RequestType.Browse, RequestLifetime.None, m_session.Object);
            }

            public async Task<BaseObjectState> AddTargetAsync(string name, BaseObjectState? node = null)
            {
                node ??= new BaseObjectState(m_parent);
                node.NodeId = new NodeId(name, Manager.NamespaceIndex);
                node.BrowseName = new QualifiedName(name, Manager.NamespaceIndex);
                node.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                m_parent.AddChild(node);
                await Manager.AddNodeAsync(Manager.SystemContext, default, node).ConfigureAwait(false);
                return node;
            }

            /// <summary>
            /// Returns the names of the children, following continuation points.
            /// </summary>
            public async Task<List<string>> BrowseAsync(uint pageSize = 0)
            {
                var names = new List<string>();
                using OperationContext context = CreateContext();
                (ArrayOf<BrowseResult> results, _) = await m_master.BrowseAsync(
                    context,
                    null!,
                    pageSize,
                    [
                        new BrowseDescription
                        {
                            NodeId = m_parent.NodeId,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                            IncludeSubtypes = true,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    ]).ConfigureAwait(false);
                while (true)
                {
                    Assert.That(results.Count, Is.EqualTo(1));
                    Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                    names.AddRange(results[0].References.ToList().Select(reference => reference.BrowseName.Name!));
                    if (results[0].ContinuationPoint.IsEmpty)
                    {
                        break;
                    }
                    Assert.That(results[0].References.Count, Is.EqualTo((int)pageSize));
                    using OperationContext next = CreateContext();
                    (results, _) = await m_master.BrowseNextAsync(next, false, [results[0].ContinuationPoint])
                        .ConfigureAwait(false);
                }
                return names;
            }

            public async ValueTask DisposeAsync()
            {
                await m_master.DisposeAsync().ConfigureAwait(false);
                Manager.Dispose();
            }

            private readonly MasterNodeManager m_master;
            private readonly BaseObjectState m_parent;
            private readonly Mock<ISession> m_session = new();
        }

        /// <summary>
        /// Overrides the role check to refuse one node.
        /// </summary>
        private sealed class DenyingNodeManager : TestableAsyncCustomNodeManager
        {
            public DenyingNodeManager(
                IServerInternal server, ApplicationConfiguration configuration, ILogger logger, string namespaceUri)
                : base(server, configuration, logger, namespaceUri)
            {
            }

            public NodeId DeniedNodeId { get; set; }

            public override ValueTask<ServiceResult> ValidateRolePermissionsAsync(
                OperationContext operationContext,
                NodeId nodeId,
                PermissionType requestedPermission,
                CancellationToken cancellationToken = default)
            {
                return !DeniedNodeId.IsNull && nodeId == DeniedNodeId
                    ? new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied))
                    : base.ValidateRolePermissionsAsync(
                        operationContext, nodeId, requestedPermission, cancellationToken);
            }
        }

        /// <summary>
        /// Replaces one node of another node manager.
        /// </summary>
        private sealed class OverridingNodeManager : TestableAsyncCustomNodeManager, INodeManagerNodeOverrides
        {
            public OverridingNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                ILogger logger,
                NodeId overridden,
                params string[] namespaceUris)
                : base(server, configuration, logger, namespaceUris)
            {
                OverriddenNodeIds = [overridden];
            }

            public ArrayOf<NodeId> OverriddenNodeIds { get; }
        }

        /// <summary>
        /// Implements the metadata of its nodes again.
        /// </summary>
        private sealed class MetadataNodeManager : TestableAsyncCustomNodeManager, IAsyncNodeManager
        {
            public MetadataNodeManager(
                IServerInternal server, ApplicationConfiguration configuration, ILogger logger, string namespaceUri)
                : base(server, configuration, logger, namespaceUri)
            {
            }

            async ValueTask<NodeMetadata?> IAsyncNodeManager.GetNodeMetadataAsync(
                OperationContext context,
                NodeHandle targetHandle,
                BrowseResultMask resultMask,
                CancellationToken cancellationToken)
            {
                NodeMetadata? metadata = await GetNodeMetadataAsync(
                    context, targetHandle, resultMask, cancellationToken).ConfigureAwait(false);
                metadata!.BrowseName = new QualifiedName("Supplied", NamespaceIndex);
                return metadata;
            }
        }

        /// <summary>
        /// Supplies its role permissions from an overridden attribute read.
        /// </summary>
        private sealed class RestrictedObjectState : BaseObjectState
        {
            public RestrictedObjectState()
                : base(null)
            {
            }

            protected override ServiceResult ReadNonValueAttribute(
                ISystemContext context, uint attributeId, ref Variant value)
            {
                if (attributeId == Attributes.RolePermissions)
                {
                    value = Variant.FromStructure(Roles(s_otherRoleId, PermissionType.Browse));
                    return ServiceResult.Good;
                }
                return base.ReadNonValueAttribute(context, attributeId, ref value);
            }
        }
    }
}
