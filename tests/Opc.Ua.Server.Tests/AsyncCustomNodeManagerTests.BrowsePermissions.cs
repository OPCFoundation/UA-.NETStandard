// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CA2000
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies that permission reads of nodes with a configuration grant await namespace defaults that
    /// are retired while they are read, and refuse the access when the policy changed meanwhile.
    /// </summary>
    public partial class AsyncCustomNodeManagerTests
    {
        private static readonly NodeId s_browserRoleId = new("BrowsePermissionBrowser", 0);
        private static readonly NodeId s_otherRoleId = new("BrowsePermissionOther", 0);

        /// <summary>
        /// Another server of the process, or a change of the Namespaces Object, can retire the namespace
        /// defaults while a Browse awaits them. A node with a configuration grant is checked against
        /// defaults that are awaited again; the reference must neither fail nor appear without the role.
        /// </summary>
        [Test]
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
        /// <remarks>
        /// All servers of the process share the generation of the defaults. The cases that retire them during
        /// every attempt would use up the attempts of a case that runs at the same time.
        /// </remarks>
        [Test]
        [NonParallelizable]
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
                return MasterNodeManager.ValidateRolePermissions(
                    m_mockServer.Object, context, metadata, PermissionType.Browse).StatusCode;
            }
        }

        /// <summary>
        /// The node, its defaults and the roles of the user can change together while retired defaults are
        /// awaited: the check must not combine a policy from before the await with one from after it.
        /// </summary>
        [Test]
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
        /// Supplies the namespace metadata of every lookup, which is numbered from one. The configuration node
        /// manager only has asynchronous lookups, like one that must resolve its references again.
        /// </summary>
        private void SetupNamespaceLookup(Func<int, NamespaceMetadataState> lookup)
        {
            int lookups = 0;
            m_browseConfiguration
                .Setup(value => value.GetNamespaceMetadataStateAsync(It.IsAny<ushort>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NamespaceMetadataState?>(lookup(++lookups)));
        }

        private Mock<IConfigurationNodeManager> m_browseConfiguration = null!;
        private static readonly string[] s_targetOnly = ["Target"];

        private static ArrayOf<RolePermissionType> Roles(NodeId roleId, PermissionType permissions)
        {
            return [new RolePermissionType { RoleId = roleId, Permissions = (uint)permissions }];
        }

        private async Task<BrowseSetup> CreateBrowseSetupAsync()
        {
            // the system contexts share the type table of the server.
            TypeTable typeTree = m_mockServer.Object.TypeTree;
            typeTree.AddSubtype(ReferenceTypeIds.References, NodeId.Null);
            typeTree.AddSubtype(ReferenceTypeIds.HierarchicalReferences, ReferenceTypeIds.References);
            typeTree.AddSubtype(ReferenceTypeIds.HasComponent, ReferenceTypeIds.HierarchicalReferences);
            var manager = new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            MasterNodeManager master = CreateDispatcher(manager, m_browseConfiguration = new Mock<IConfigurationNodeManager>());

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
    }
}
