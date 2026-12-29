// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335, CU "Base Info Server Capabilities" 020-073)
    /// for the RoleSet management methods of OPC 10000-18: AddRole / RemoveRole,
    /// AddIdentity / RemoveIdentity, AddApplication / RemoveApplication and
    /// AddEndpoint / RemoveEndpoint, as the SecurityAdmin and as a user without
    /// administrator rights. Every change is reverted by the test that makes it.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("BaseInfoRoleManagement")]
    public class BaseInfoRoleManagementComplianceTests : BaseInfoComplianceTestBase
    {
        private const string TargetRoleName = "CttComplianceTargetRole";

        private ISession m_admin = null!;
        private ISession m_user = null!;
        private NodeId m_targetRole;

        /// <summary>
        /// The dynamic role has no Applications / Endpoints properties, so the
        /// application and endpoint cases use a well-known role (and restore it).
        /// </summary>
        private readonly NodeId m_appRole = ObjectIds.WellKnownRole_Supervisor;

        [OneTimeSetUp]
        public async Task RoleFixtureSetUpAsync()
        {
            m_admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            Assert.That(m_admin, Is.Not.Null, "The server must expose a UserName endpoint.");
            m_user = await ClientFixture.ConnectAsync(
                ServerUrl,
                m_admin.Endpoint.SecurityPolicyUri!,
                userIdentity: new UserIdentity(PlainUserName, "password"u8)).ConfigureAwait(false);

            // A dedicated dynamic role is the target of the identity, application
            // and endpoint tests so that the well-known roles stay untouched.
            CallMethodResult add = await AddRoleAsync(m_admin, TargetRoleName, string.Empty)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(add.StatusCode), Is.True, $"AddRole: {add.StatusCode}");
            m_targetRole = add.OutputArguments[0].GetNodeId();
        }

        [OneTimeTearDown]
        public async Task RoleFixtureTearDownAsync()
        {
            if (m_admin != null && !m_targetRole.IsNull)
            {
                await RemoveRoleAsync(m_admin, m_targetRole).ConfigureAwait(false);
            }
            await CloseAsync(m_user).ConfigureAwait(false);
            await CloseAsync(m_admin).ConfigureAwait(false);
        }

        // ----------------------------------------------------------------
        // RoleSet browse, AddRole, RemoveRole
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 020")]
        public async Task BrowseRoleSetIdentifiesDefinedRolesAsync()
        {
            List<ReferenceDescription> children = await BrowseAllAsync(
                ObjectIds.Server_ServerCapabilities_RoleSet, session: m_admin).ConfigureAwait(false);

            var roles = children.Where(r => r.NodeClass == NodeClass.Object).ToList();
            Assert.That(roles, Is.Not.Empty, "RoleSet must contain Role objects.");
            foreach (ReferenceDescription role in roles)
            {
                var typeDefinition = ExpandedNodeId.ToNodeId(role.TypeDefinition, m_admin.NamespaceUris);
                Assert.That(typeDefinition, Is.EqualTo(ObjectTypeIds.RoleType),
                    $"Role {role.BrowseName} must be of RoleType.");
            }

            foreach (NodeId wellKnown in new[]
            {
                ObjectIds.WellKnownRole_Anonymous,
                ObjectIds.WellKnownRole_AuthenticatedUser,
                ObjectIds.WellKnownRole_Observer,
                ObjectIds.WellKnownRole_Operator,
                ObjectIds.WellKnownRole_Engineer,
                ObjectIds.WellKnownRole_Supervisor,
                ObjectIds.WellKnownRole_ConfigureAdmin,
                ObjectIds.WellKnownRole_SecurityAdmin
            })
            {
                Assert.That(roles.Any(r => ExpandedNodeId.ToNodeId(r.NodeId, m_admin.NamespaceUris) == wellKnown),
                    Is.True, $"RoleSet must contain the well-known role {wellKnown}.");
            }

            Assert.That(children.Any(r => r.NodeClass == NodeClass.Method && r.BrowseName.Name == "AddRole"), Is.True);
            Assert.That(children.Any(r => r.NodeClass == NodeClass.Method && r.BrowseName.Name == "RemoveRole"), Is.True);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 021")]
        public async Task AddRoleWithNamespaceUriAsync()
        {
            // The literal CTT namespace is not registered in this server; a role
            // BrowseName can only be qualified by a registered namespace (an unknown
            // URI returns Bad_InvalidArgument), so the server's model namespace is used.
            string namespaceUri = Constants.ReferenceServerNamespaceUri;
            CallMethodResult add = await AddRoleAsync(m_admin, "Role1-Admin", namespaceUri).ConfigureAwait(false);
            Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.Good));
            NodeId roleId = add.OutputArguments[0].GetNodeId();
            try
            {
                Assert.That(roleId.IsNull, Is.False, "AddRole must return the NodeId of the new Role.");
                DataValue browseName = await ReadAsync(roleId, Attributes.BrowseName, m_admin).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(browseName.StatusCode), Is.True);
                QualifiedName qn = browseName.WrappedValue.GetQualifiedName();
                Assert.That(qn.Name, Is.EqualTo("Role1-Admin"));
                Assert.That(qn.NamespaceIndex,
                    Is.EqualTo((ushort)m_admin.NamespaceUris.GetIndex(namespaceUri)));

                List<ReferenceDescription> children = await BrowseAllAsync(
                    ObjectIds.Server_ServerCapabilities_RoleSet, session: m_admin).ConfigureAwait(false);
                Assert.That(children.Any(r => ExpandedNodeId.ToNodeId(r.NodeId, m_admin.NamespaceUris) == roleId),
                    Is.True, "The new Role must be a component of the RoleSet.");
            }
            finally
            {
                await RemoveRoleAsync(m_admin, roleId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 022")]
        public async Task AddRoleWithNumericNamespaceUriFailsAsync()
        {
            CallMethodResult add = await CallAsync(
                m_admin,
                ObjectIds.Server_ServerCapabilities_RoleSet,
                MethodIds.Server_ServerCapabilities_RoleSet_AddRole,
                Variant.From("Role1-Admin"),
                Variant.From(123456)).ConfigureAwait(false);
            if (StatusCode.IsGood(add.StatusCode))
            {
                await RemoveRoleAsync(m_admin, add.OutputArguments[0].GetNodeId()).ConfigureAwait(false);
            }
            Assert.That(add.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadInvalidArgument).Or.EqualTo(StatusCodes.BadTypeMismatch));
            Assert.That(await RoleExistsAsync("Role1-Admin").ConfigureAwait(false), Is.False);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 023")]
        public async Task AddRoleWithEmptyNameFailsAsync()
        {
            CallMethodResult add = await AddRoleAsync(m_admin, string.Empty, string.Empty)
                .ConfigureAwait(false);
            Assert.That(add.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 024")]
        public async Task AddRoleWithoutPermissionIsDeniedAsync()
        {
            CallMethodResult add = await AddRoleAsync(m_user, "Role1-Admin", string.Empty).ConfigureAwait(false);
            if (StatusCode.IsGood(add.StatusCode))
            {
                await RemoveRoleAsync(m_admin, add.OutputArguments[0].GetNodeId()).ConfigureAwait(false);
            }
            Assert.That(add.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(await RoleExistsAsync("Role1-Admin").ConfigureAwait(false), Is.False);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 025")]
        public async Task AddRoleWithMissingArgumentsFailsAsync()
        {
            CallMethodResult none = await CallAsync(
                m_admin,
                ObjectIds.Server_ServerCapabilities_RoleSet,
                MethodIds.Server_ServerCapabilities_RoleSet_AddRole).ConfigureAwait(false);
            Assert.That(none.StatusCode.Code, Is.EqualTo(StatusCodes.BadArgumentsMissing));

            CallMethodResult nameOnly = await CallAsync(
                m_admin,
                ObjectIds.Server_ServerCapabilities_RoleSet,
                MethodIds.Server_ServerCapabilities_RoleSet_AddRole,
                Variant.From("Role1-Admin")).ConfigureAwait(false);
            if (StatusCode.IsGood(nameOnly.StatusCode))
            {
                await RemoveRoleAsync(m_admin, nameOnly.OutputArguments[0].GetNodeId()).ConfigureAwait(false);
            }
            Assert.That(nameOnly.StatusCode.Code, Is.EqualTo(StatusCodes.BadArgumentsMissing));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 026")]
        public async Task AddRoleInLoopOfHundredAsync()
        {
            var added = new List<NodeId>();
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    CallMethodResult add = await AddRoleAsync(m_admin, $"CttLoopRole{i:D3}", string.Empty)
                        .ConfigureAwait(false);
                    if (add.StatusCode == StatusCodes.BadNotSupported ||
                        add.StatusCode == StatusCodes.BadResourceUnavailable)
                    {
                        // The server reached its maximum number of Roles.
                        Assert.That(added, Is.Not.Empty, "At least one Role must be addable.");
                        break;
                    }
                    Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.Good), $"AddRole #{i}");
                    added.Add(add.OutputArguments[0].GetNodeId());
                }
                Assert.That(added.Distinct().Count(), Is.EqualTo(added.Count),
                    "Every Role must get its own NodeId.");
            }
            finally
            {
                foreach (NodeId roleId in added)
                {
                    CallMethodResult remove = await RemoveRoleAsync(m_admin, roleId).ConfigureAwait(false);
                    Assert.That(remove.StatusCode, Is.EqualTo(StatusCodes.Good));
                }
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 028")]
        public async Task AddRoleTwiceFailsWithAlreadyExistsAsync()
        {
            CallMethodResult first = await AddRoleAsync(m_admin, "Role1-Admin", string.Empty).ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            NodeId roleId = first.OutputArguments[0].GetNodeId();
            try
            {
                CallMethodResult second = await AddRoleAsync(m_admin, "Role1-Admin", string.Empty)
                    .ConfigureAwait(false);
                Assert.That(second.StatusCode.Code, Is.EqualTo(StatusCodes.BadAlreadyExists));
            }
            finally
            {
                await RemoveRoleAsync(m_admin, roleId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 029")]
        public async Task RemoveRoleRemovesRoleNodeAsync()
        {
            CallMethodResult add = await AddRoleAsync(m_admin, "CttRemoveRole", string.Empty).ConfigureAwait(false);
            Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.Good));
            NodeId roleId = add.OutputArguments[0].GetNodeId();

            CallMethodResult remove = await RemoveRoleAsync(m_admin, roleId).ConfigureAwait(false);
            Assert.That(remove.StatusCode, Is.EqualTo(StatusCodes.Good));

            Assert.That(await RoleExistsAsync("CttRemoveRole").ConfigureAwait(false), Is.False,
                "The removed Role must no longer be a component of the RoleSet.");
            DataValue browseName = await ReadAsync(roleId, Attributes.BrowseName, m_admin).ConfigureAwait(false);
            Assert.That(browseName.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 030")]
        public async Task RemoveRoleOfNonRoleNodeFailsAsync()
        {
            CallMethodResult remove = await RemoveRoleAsync(m_admin, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(remove.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadNodeIdUnknown).Or.EqualTo(StatusCodes.BadInvalidArgument));
            DataValue browseName = await ReadAsync(ObjectIds.Server, Attributes.BrowseName).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(browseName.StatusCode), Is.True, "The Server object must still exist.");
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 031")]
        public async Task RemoveRoleOfUnknownNodeFailsAsync()
        {
            CallMethodResult remove = await RemoveRoleAsync(
                m_admin, new NodeId("unknown-node-id-at-", 0)).ConfigureAwait(false);
            Assert.That(remove.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 032")]
        public async Task RemoveRoleWithoutPermissionIsDeniedAsync()
        {
            CallMethodResult add = await AddRoleAsync(m_admin, "CttProtectedRole", string.Empty).ConfigureAwait(false);
            Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.Good));
            NodeId roleId = add.OutputArguments[0].GetNodeId();
            try
            {
                CallMethodResult remove = await RemoveRoleAsync(m_user, roleId).ConfigureAwait(false);
                Assert.That(remove.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(await RoleExistsAsync("CttProtectedRole").ConfigureAwait(false), Is.True,
                    "The Role must still exist after the denied RemoveRole.");
            }
            finally
            {
                await RemoveRoleAsync(m_admin, roleId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 033")]
        public async Task RemoveRoleOfFixedRoleIsRejectedAsync()
        {
            // Anonymous, AuthenticatedUser and TrustedApplication are fixed by the server.
            foreach (NodeId fixedRole in new[]
            {
                ObjectIds.WellKnownRole_Anonymous,
                ObjectIds.WellKnownRole_AuthenticatedUser
            })
            {
                CallMethodResult remove = await RemoveRoleAsync(m_admin, fixedRole).ConfigureAwait(false);
                Assert.That(remove.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadRequestNotAllowed).Or.EqualTo(StatusCodes.BadNotSupported),
                    $"RemoveRole({fixedRole})");
                DataValue browseName = await ReadAsync(fixedRole, Attributes.BrowseName, m_admin)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(browseName.StatusCode), Is.True,
                    "The fixed Role must still exist.");
            }
        }

        // ----------------------------------------------------------------
        // Identity mapping rules
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 035")]
        public async Task AddIdentityForEachMappingTypeAsync()
        {
            NodeId addIdentity = await RequireRoleMethodAsync(m_targetRole, "AddIdentity").ConfigureAwait(false);
            NodeId removeIdentity = await RequireRoleMethodAsync(m_targetRole, "RemoveIdentity").ConfigureAwait(false);

            var rules = new List<IdentityMappingRuleType>
            {
                Rule(IdentityCriteriaType.UserName, "ctt-compliance-user"),
                Rule(IdentityCriteriaType.Thumbprint, "0123456789ABCDEF0123456789ABCDEF01234567"),
                Rule(IdentityCriteriaType.Role, "CttComplianceExternalRole"),
                Rule(IdentityCriteriaType.GroupId, "ctt-compliance-group"),
                Rule(IdentityCriteriaType.Anonymous, string.Empty),
                Rule(IdentityCriteriaType.AuthenticatedUser, string.Empty),
                Rule(IdentityCriteriaType.Application, "urn:opcfoundation.org:ctt:compliance"),
                Rule(IdentityCriteriaType.X509Subject, "CN=\"ctt compliance\"/O=\"OPC Foundation\""),
                Rule(IdentityCriteriaType.TrustedApplication, string.Empty)
            };

            var added = new List<IdentityMappingRuleType>();
            try
            {
                foreach (IdentityMappingRuleType rule in rules)
                {
                    CallMethodResult result = await CallAsync(
                        m_admin, m_targetRole, addIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
                    Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), $"AddIdentity {rule.CriteriaType}");
                    added.Add(rule);
                }

                ArrayOf<IdentityMappingRuleType> identities = await ReadIdentitiesAsync().ConfigureAwait(false);
                foreach (IdentityMappingRuleType rule in rules)
                {
                    Assert.That(identities.ToArray()!.Any(i => i.CriteriaType == rule.CriteriaType &&
                        (i.Criteria ?? string.Empty) == rule.Criteria), Is.True,
                        $"Identities must contain the {rule.CriteriaType} rule.");
                }
            }
            finally
            {
                foreach (IdentityMappingRuleType rule in added)
                {
                    CallMethodResult result = await CallAsync(
                        m_admin, m_targetRole, removeIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
                    Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), $"RemoveIdentity {rule.CriteriaType}");
                }
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 036")]
        public async Task AddIdentityWithEmptyCriteriaFailsAsync()
        {
            NodeId addIdentity = await RequireRoleMethodAsync(m_targetRole, "AddIdentity").ConfigureAwait(false);
            foreach (IdentityCriteriaType type in new[]
            {
                IdentityCriteriaType.UserName,
                IdentityCriteriaType.Thumbprint,
                IdentityCriteriaType.Role,
                IdentityCriteriaType.GroupId,
                IdentityCriteriaType.Application,
                IdentityCriteriaType.X509Subject
            })
            {
                CallMethodResult result = await CallAsync(
                    m_admin, m_targetRole, addIdentity, Variant.FromStructure(Rule(type, string.Empty)))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument), $"{type}");
            }
            Assert.That((await ReadIdentitiesAsync().ConfigureAwait(false)).Count, Is.Zero);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 037")]
        public async Task AddIdentityNotAllowedByServerFailsAsync()
        {
            NodeId addIdentity = await RequireRoleMethodAsync(m_targetRole, "AddIdentity").ConfigureAwait(false);
            IdentityMappingRuleType[] rules = new[]
            {
                // criteria not allowed for these types
                Rule(IdentityCriteriaType.Anonymous, PlainUserName),
                Rule(IdentityCriteriaType.AuthenticatedUser, PlainUserName),
                Rule(IdentityCriteriaType.TrustedApplication, "urn:any"),
                // malformed thumbprint and subject name
                Rule(IdentityCriteriaType.Thumbprint, "ab cd ef"),
                Rule(IdentityCriteriaType.X509Subject, "not a subject"),
                // undefined criteria type
                Rule((IdentityCriteriaType)99, "x")
            };
            foreach (IdentityMappingRuleType rule in rules)
            {
                CallMethodResult result = await CallAsync(
                    m_admin, m_targetRole, addIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
                Assert.That(result.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadInvalidArgument)
                        .Or.EqualTo(StatusCodes.BadNotSupported)
                        .Or.EqualTo(StatusCodes.BadRequestNotAllowed),
                    $"{rule.CriteriaType} '{rule.Criteria}'");
            }
            Assert.That((await ReadIdentitiesAsync().ConfigureAwait(false)).Count, Is.Zero);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 039")]
        public async Task AddIdentityTwiceFailsWithAlreadyExistsAsync()
        {
            NodeId addIdentity = await RequireRoleMethodAsync(m_targetRole, "AddIdentity").ConfigureAwait(false);
            NodeId removeIdentity = await RequireRoleMethodAsync(m_targetRole, "RemoveIdentity").ConfigureAwait(false);
            IdentityMappingRuleType rule = Rule(IdentityCriteriaType.UserName, "ctt-duplicate-user");

            CallMethodResult first = await CallAsync(
                m_admin, m_targetRole, addIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                CallMethodResult second = await CallAsync(
                    m_admin, m_targetRole, addIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
                Assert.That(second.StatusCode.Code, Is.EqualTo(StatusCodes.BadAlreadyExists));
                Assert.That((await ReadIdentitiesAsync().ConfigureAwait(false)).Count, Is.EqualTo(1));
            }
            finally
            {
                await CallAsync(m_admin, m_targetRole, removeIdentity, Variant.FromStructure(rule))
                    .ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 041")]
        public async Task RemoveIdentityWithoutPermissionIsDeniedAsync()
        {
            NodeId addIdentity = await RequireRoleMethodAsync(m_targetRole, "AddIdentity").ConfigureAwait(false);
            NodeId removeIdentity = await RequireRoleMethodAsync(m_targetRole, "RemoveIdentity").ConfigureAwait(false);
            IdentityMappingRuleType rule = Rule(IdentityCriteriaType.UserName, "ctt-protected-user");

            CallMethodResult add = await CallAsync(
                m_admin, m_targetRole, addIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
            Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                CallMethodResult remove = await CallAsync(
                    m_user, m_targetRole, removeIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
                Assert.That(remove.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That((await ReadIdentitiesAsync().ConfigureAwait(false)).Count, Is.EqualTo(1),
                    "The rule must still exist after the denied RemoveIdentity.");
            }
            finally
            {
                CallMethodResult cleanup = await CallAsync(
                    m_admin, m_targetRole, removeIdentity, Variant.FromStructure(rule)).ConfigureAwait(false);
                Assert.That(cleanup.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
        }

        /// <summary>
        /// A Role without identities is granted to no Session, so nodes whose only permissions
        /// belong to that Role are not accessible to anybody, the administrator included.
        /// </summary>
        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 042")]
        public async Task NodesOfARoleWithoutIdentitiesAreNotAccessibleAsync()
        {
            NodeId[] nodeIds = [ToNodeId(Constants.ScalarStaticInt32), ToNodeId(Constants.ScalarStaticString)];
            var values = new Variant[nodeIds.Length];
            var nodes = new NodeState[nodeIds.Length];
            var rolePermissions = new ArrayOf<RolePermissionType>[nodeIds.Length];
            Server.IServerInternal server = ReferenceServer.CurrentInstance;
            for (int ii = 0; ii < nodeIds.Length; ii++)
            {
                nodes[ii] = (await server.NodeManager.FindNodeInAddressSpaceAsync(nodeIds[ii])
                    .ConfigureAwait(false))!;
                Assert.That(nodes[ii], Is.Not.Null);
                rolePermissions[ii] = nodes[ii].RolePermissions;

                DataValue value = await ReadAsync(nodeIds[ii], session: m_user).ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good), "readable before");
                values[ii] = value.WrappedValue;
            }

            CallMethodResult add = await AddRoleAsync(m_admin, "CttUnassignedRole", string.Empty)
                .ConfigureAwait(false);
            Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.Good));
            NodeId roleId = add.OutputArguments[0].GetNodeId();
            ISession? member = null;
            try
            {
                Variant identities = await ReadRolePropertyAsync(roleId, BrowseNames.Identities)
                    .ConfigureAwait(false);
                Assert.That(
                    identities.IsNull ||
                    (identities.TryGetStructure(out ArrayOf<IdentityMappingRuleType> rules) && rules.Count == 0),
                    Is.True,
                    "The new Role must have no identities.");

                foreach (NodeState node in nodes)
                {
                    node.RolePermissions =
                    [
                        new RolePermissionType
                        {
                            RoleId = roleId,
                            Permissions = (uint)(PermissionType.Browse | PermissionType.Read | PermissionType.Write)
                        }
                    ];
                    node.ClearChangeMasks(server.DefaultSystemContext, false);
                }

                // Session is anonymous; new Sessions are used because Roles are granted on activation.
                foreach (ISession session in new[] { Session, m_user, m_admin })
                {
                    await AssertAccessAsync(session, StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
                }
                member = await ConnectAsPlainUserAsync().ConfigureAwait(false);
                await AssertAccessAsync(member, StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
                await CloseAsync(member).ConfigureAwait(false);
                member = null;

                // the Role itself grants the access once a user is mapped to it.
                NodeId addIdentity = await RequireRoleMethodAsync(roleId, "AddIdentity").ConfigureAwait(false);
                CallMethodResult mapped = await CallAsync(
                    m_admin,
                    roleId,
                    addIdentity,
                    Variant.FromStructure(Rule(IdentityCriteriaType.UserName, PlainUserName))).ConfigureAwait(false);
                Assert.That(mapped.StatusCode, Is.EqualTo(StatusCodes.Good));
                member = await ConnectAsPlainUserAsync().ConfigureAwait(false);
                await AssertAccessAsync(member, StatusCodes.Good).ConfigureAwait(false);
                await AssertAccessAsync(m_admin, StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
            }
            finally
            {
                for (int ii = 0; ii < nodes.Length; ii++)
                {
                    nodes[ii].RolePermissions = rolePermissions[ii];
                    nodes[ii].ClearChangeMasks(server.DefaultSystemContext, false);
                }
                await CloseAsync(member!).ConfigureAwait(false);
                await RemoveRoleAsync(m_admin, roleId).ConfigureAwait(false);
            }

            async Task AssertAccessAsync(ISession session, StatusCode expected)
            {
                string user = session.Identity.DisplayName ?? "Anonymous";
                for (int ii = 0; ii < nodeIds.Length; ii++)
                {
                    NodeId nodeId = nodeIds[ii];
                    BrowseResponse browse = await session.BrowseAsync(
                        null,
                        null,
                        0,
                        [
                            new BrowseDescription
                            {
                                NodeId = nodeId,
                                BrowseDirection = BrowseDirection.Both,
                                ReferenceTypeId = ReferenceTypeIds.References,
                                IncludeSubtypes = true,
                                ResultMask = (uint)BrowseResultMask.All
                            }
                        ],
                        CancellationToken.None).ConfigureAwait(false);
                    Assert.That(browse.Results[0].StatusCode, Is.EqualTo(expected), $"Browse {nodeId} as {user}");

                    DataValue value = await ReadAsync(nodeId, session: session).ConfigureAwait(false);
                    Assert.That(value.StatusCode, Is.EqualTo(expected), $"Read {nodeId} as {user}");
                    DataValue browseName = await ReadAsync(nodeId, Attributes.BrowseName, session)
                        .ConfigureAwait(false);
                    Assert.That(browseName.StatusCode, Is.EqualTo(expected), $"Read BrowseName {nodeId} as {user}");

                    WriteResponse write = await session.WriteAsync(
                        null,
                        [
                            new WriteValue
                            {
                                NodeId = nodeId,
                                AttributeId = Attributes.Value,
                                Value = new DataValue(values[ii])
                            }
                        ],
                        CancellationToken.None).ConfigureAwait(false);
                    Assert.That(write.Results[0], Is.EqualTo(expected), $"Write {nodeId} as {user}");
                }
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 043")]
        public async Task UserWithoutConfiguredRoleGetsNoAdministratorAccessAsync()
        {
            // user1 is not named by any identity mapping rule of a configured role;
            // the session is established (it is only an AuthenticatedUser) but it
            // gets none of the rights of the administrator roles.
            Assert.That(m_user.Connected, Is.True);
            NodeId identities = await FindChildAsync(
                ObjectIds.WellKnownRole_SecurityAdmin, BrowseNames.Identities, m_admin).ConfigureAwait(false);
            Assert.That(identities.IsNull, Is.False);

            DataValue adminRead = await ReadAsync(identities, Attributes.Value, m_admin).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(adminRead.StatusCode), Is.True);

            DataValue userRead = await ReadAsync(identities, Attributes.Value, m_user).ConfigureAwait(false);
            Assert.That(userRead.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadUserAccessDenied).Or.EqualTo(StatusCodes.BadNotReadable));

            CallMethodResult add = await AddRoleAsync(m_user, "CttNoRoleUserRole", string.Empty).ConfigureAwait(false);
            Assert.That(add.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        // ----------------------------------------------------------------
        // Applications
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 044")]
        public async Task AddApplicationWithBlankUriFailsAsync()
        {
            await AssertAddApplicationInvalidAsync(" ").ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 045")]
        public async Task AddApplicationWithoutArgumentFailsAsync()
        {
            NodeId method = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(m_admin, m_appRole, method).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadArgumentsMissing));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 046")]
        public async Task AddApplicationWithInvalidUriFailsAsync()
        {
            await AssertAddApplicationInvalidAsync("not.a.uri").ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 047")]
        public async Task AddApplicationWithServerOwnUriAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            string serverUri = ServerFixture.Config.ApplicationUri!;

            CallMethodResult result = await CallAsync(m_admin, m_appRole, add, Variant.From(serverUri))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode.Code,
                Is.EqualTo(StatusCodes.Good).Or.EqualTo(StatusCodes.BadInvalidArgument)
                    .Or.EqualTo(StatusCodes.BadRequestNotAllowed));
            if (StatusCode.IsGood(result.StatusCode))
            {
                Assert.That(await ReadApplicationsAsync().ConfigureAwait(false), Has.Member(serverUri));
                CallMethodResult cleanup = await CallAsync(m_admin, m_appRole, remove, Variant.From(serverUri))
                    .ConfigureAwait(false);
                Assert.That(cleanup.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            Assert.That(await ReadApplicationsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 048")]
        public async Task AddApplicationTwiceFailsWithAlreadyExistsAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            const string uri = "urn:opcfoundation.org:ctt:duplicate";

            CallMethodResult first = await CallAsync(m_admin, m_appRole, add, Variant.From(uri)).ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                CallMethodResult second = await CallAsync(m_admin, m_appRole, add, Variant.From(uri))
                    .ConfigureAwait(false);
                Assert.That(second.StatusCode.Code, Is.EqualTo(StatusCodes.BadAlreadyExists));
                Assert.That((await ReadApplicationsAsync().ConfigureAwait(false)).Count(u => u == uri), Is.EqualTo(1));
            }
            finally
            {
                await CallAsync(m_admin, m_appRole, remove, Variant.From(uri)).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 049")]
        public async Task AddApplicationWithoutPermissionIsDeniedAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_user, m_appRole, add, Variant.From("urn:opcfoundation.org:ctt:denied")).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(await ReadApplicationsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 050")]
        public async Task AddApplicationWithLongRandomUriFailsAsync()
        {
            await AssertAddApplicationInvalidAsync(RandomString(4096)).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 051")]
        public async Task AddApplicationWithWrongArgumentTypeFailsAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(m_admin, m_appRole, add, Variant.From(4096u))
                .ConfigureAwait(false);
            AssertWrongArgumentType(result);
            Assert.That(await ReadApplicationsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 052")]
        public async Task AddApplicationWithTooManyArgumentsFailsAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, add,
                Variant.From("urn:opcfoundation.org:ctt:extra"), Variant.From(true)).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadTooManyArguments));
            Assert.That(await ReadApplicationsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 053")]
        public async Task RemoveApplicationNotRegisteredFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, remove, Variant.From("urn:opcfoundation.org:ctt:unknown")).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotFound));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 054")]
        public async Task RemoveApplicationWithoutPermissionIsDeniedAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            const string uri = "urn:opcfoundation.org:ctt:protected";
            CallMethodResult first = await CallAsync(m_admin, m_appRole, add, Variant.From(uri)).ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                CallMethodResult result = await CallAsync(m_user, m_appRole, remove, Variant.From(uri))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(await ReadApplicationsAsync().ConfigureAwait(false), Has.Member(uri));
            }
            finally
            {
                CallMethodResult cleanup = await CallAsync(m_admin, m_appRole, remove, Variant.From(uri))
                    .ConfigureAwait(false);
                Assert.That(cleanup.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 055")]
        public async Task RemoveApplicationWithoutArgumentFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(m_admin, m_appRole, remove).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadArgumentsMissing));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 056")]
        public async Task RemoveApplicationWithInvalidUriFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(m_admin, m_appRole, remove, Variant.From("not.a.uri"))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadNotFound).Or.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 057")]
        public async Task RemoveApplicationWithLongRandomUriFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(m_admin, m_appRole, remove, Variant.From(RandomString(4096)))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadNotFound).Or.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 058")]
        public async Task RemoveApplicationWithWrongArgumentTypeFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(m_admin, m_appRole, remove, Variant.From(4096u))
                .ConfigureAwait(false);
            AssertWrongArgumentType(result);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 059")]
        public async Task RemoveApplicationWithTooManyArgumentsFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, remove,
                Variant.From("urn:opcfoundation.org:ctt:extra"), Variant.From(true)).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadTooManyArguments));
        }

        // ----------------------------------------------------------------
        // Endpoints
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 060")]
        public async Task AddEndpointWithValidUrlAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            EndpointType endpoint = Endpoint("opc.tcp://ctt-compliance-host:4840");

            CallMethodResult result = await CallAsync(m_admin, m_appRole, add, Variant.FromStructure(endpoint))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                Assert.That((await ReadEndpointsAsync().ConfigureAwait(false)).Select(e => e.EndpointUrl),
                    Has.Member(endpoint.EndpointUrl));
            }
            finally
            {
                await CallAsync(m_admin, m_appRole, remove, Variant.FromStructure(endpoint)).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 061")]
        public async Task AddEndpointWithEmptyUrlFailsAsync()
        {
            await AssertAddEndpointInvalidAsync(string.Empty).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 062")]
        public async Task AddEndpointWithInvalidUrlFailsAsync()
        {
            foreach (string url in new[] { "localhost", "tcp.opc://localhost:4840", "://:4840", "& ping localhost" })
            {
                await AssertAddEndpointInvalidAsync(url).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 063")]
        public async Task AddEndpointWithWrongArgumentTypeFailsAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, add, Variant.From("opc.tcp://ctt-compliance-host:4840")).ConfigureAwait(false);
            AssertWrongArgumentType(result);
            Assert.That(await ReadEndpointsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 064")]
        public async Task AddEndpointWithTooManyArgumentsFailsAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, add,
                Variant.FromStructure(Endpoint("opc.tcp://ctt-compliance-host:4840")),
                Variant.From(true)).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadTooManyArguments));
            Assert.That(await ReadEndpointsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 065")]
        public async Task AddEndpointTwiceFailsWithAlreadyExistsAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            EndpointType endpoint = Endpoint("opc.tcp://ctt-duplicate-host:4840");

            CallMethodResult first = await CallAsync(m_admin, m_appRole, add, Variant.FromStructure(endpoint))
                .ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                CallMethodResult second = await CallAsync(m_admin, m_appRole, add, Variant.FromStructure(endpoint))
                    .ConfigureAwait(false);
                Assert.That(second.StatusCode.Code, Is.EqualTo(StatusCodes.BadAlreadyExists));
                Assert.That(await ReadEndpointsAsync().ConfigureAwait(false), Has.Count.EqualTo(1));
            }
            finally
            {
                await CallAsync(m_admin, m_appRole, remove, Variant.FromStructure(endpoint)).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 066")]
        public async Task AddEndpointWithoutPermissionIsDeniedAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_user, m_appRole, add,
                Variant.FromStructure(Endpoint("opc.tcp://ctt-denied-host:4840"))).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(await ReadEndpointsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 067")]
        public async Task AddEndpointWithLongRandomUrlFailsAsync()
        {
            await AssertAddEndpointInvalidAsync(RandomString(4096)).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 068")]
        public async Task RemoveEndpointThatExistsAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            EndpointType endpoint = Endpoint("opc.tcp://ctt-remove-host:4840");
            CallMethodResult first = await CallAsync(m_admin, m_appRole, add, Variant.FromStructure(endpoint))
                .ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));

            CallMethodResult result = await CallAsync(m_admin, m_appRole, remove, Variant.FromStructure(endpoint))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await ReadEndpointsAsync().ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 069")]
        public async Task RemoveEndpointThatDoesNotExistFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, remove,
                Variant.FromStructure(Endpoint("opc.tcp://ctt-unknown-host:4840"))).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotFound));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 070")]
        public async Task RemoveEndpointWithoutPermissionIsDeniedAsync()
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            EndpointType endpoint = Endpoint("opc.tcp://ctt-protected-host:4840");
            CallMethodResult first = await CallAsync(m_admin, m_appRole, add, Variant.FromStructure(endpoint))
                .ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                CallMethodResult result = await CallAsync(m_user, m_appRole, remove, Variant.FromStructure(endpoint))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(await ReadEndpointsAsync().ConfigureAwait(false), Has.Count.EqualTo(1));
            }
            finally
            {
                CallMethodResult cleanup = await CallAsync(
                    m_admin, m_appRole, remove, Variant.FromStructure(endpoint)).ConfigureAwait(false);
                Assert.That(cleanup.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 071")]
        public async Task RemoveEndpointWithWrongArgumentTypeFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, remove, Variant.From("opc.tcp://ctt-compliance-host:4840")).ConfigureAwait(false);
            AssertWrongArgumentType(result);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 072")]
        public async Task RemoveEndpointWithTooManyArgumentsFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, remove,
                Variant.FromStructure(Endpoint("opc.tcp://ctt-compliance-host:4840")),
                Variant.From(true)).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadTooManyArguments));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 073")]
        public async Task RemoveEndpointWithLongRandomUrlFailsAsync()
        {
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                m_admin, m_appRole, remove,
                Variant.FromStructure(Endpoint(RandomString(4096)))).ConfigureAwait(false);
            Assert.That(result.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadNotFound).Or.EqualTo(StatusCodes.BadInvalidArgument));
        }

        // ----------------------------------------------------------------
        // helpers
        // ----------------------------------------------------------------

        private static Task<CallMethodResult> AddRoleAsync(ISession session, string roleName, string namespaceUri)
        {
            return CallAsync(
                session,
                ObjectIds.Server_ServerCapabilities_RoleSet,
                MethodIds.Server_ServerCapabilities_RoleSet_AddRole,
                Variant.From(roleName),
                Variant.From(namespaceUri));
        }

        private static Task<CallMethodResult> RemoveRoleAsync(ISession session, NodeId roleId)
        {
            return CallAsync(
                session,
                ObjectIds.Server_ServerCapabilities_RoleSet,
                MethodIds.Server_ServerCapabilities_RoleSet_RemoveRole,
                Variant.From(roleId));
        }

        private async Task<bool> RoleExistsAsync(string browseName)
        {
            List<ReferenceDescription> children = await BrowseAllAsync(
                ObjectIds.Server_ServerCapabilities_RoleSet, session: m_admin).ConfigureAwait(false);
            return children.Any(r => r.NodeClass == NodeClass.Object &&
                string.Equals(r.BrowseName.Name, browseName, StringComparison.Ordinal));
        }

        private async Task<NodeId> RequireRoleMethodAsync(NodeId roleId, string methodName)
        {
            NodeId methodId = await FindChildAsync(roleId, methodName, m_admin).ConfigureAwait(false);
            Assert.That(methodId.IsNull, Is.False, $"Role must expose the {methodName} method.");
            return methodId;
        }

        private async Task<Variant> ReadRolePropertyAsync(NodeId roleId, string propertyName)
        {
            NodeId property = await FindChildAsync(roleId, propertyName, m_admin).ConfigureAwait(false);
            Assert.That(property.IsNull, Is.False, $"Role must expose the {propertyName} property.");
            DataValue dv = await ReadAsync(property, Attributes.Value, m_admin).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(dv.StatusCode), Is.True, $"Read {propertyName}: {dv.StatusCode}");
            return dv.WrappedValue;
        }

        private async Task<ArrayOf<IdentityMappingRuleType>> ReadIdentitiesAsync()
        {
            Variant value = await ReadRolePropertyAsync(m_targetRole, BrowseNames.Identities).ConfigureAwait(false);
            if (value.IsNull)
            {
                return default;
            }
            Assert.That(value.TryGetStructure(out ArrayOf<IdentityMappingRuleType> rules), Is.True);
            return rules;
        }

        private async Task<List<string>> ReadApplicationsAsync()
        {
            Variant value = await ReadRolePropertyAsync(m_appRole, BrowseNames.Applications).ConfigureAwait(false);
            var list = new List<string>();
            if (!value.IsNull)
            {
                Assert.That(value.TryGetValue(out ArrayOf<string> uris), Is.True);
                list.AddRange(uris);
            }
            return list;
        }

        private async Task<List<EndpointType>> ReadEndpointsAsync()
        {
            Variant value = await ReadRolePropertyAsync(m_appRole, BrowseNames.Endpoints).ConfigureAwait(false);
            var list = new List<EndpointType>();
            if (!value.IsNull)
            {
                Assert.That(value.TryGetStructure(out ArrayOf<EndpointType> endpoints), Is.True);
                list.AddRange(endpoints);
            }
            return list;
        }

        private async Task AssertAddApplicationInvalidAsync(string applicationUri)
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddApplication").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveApplication").ConfigureAwait(false);
            CallMethodResult result = await CallAsync(m_admin, m_appRole, add, Variant.From(applicationUri))
                .ConfigureAwait(false);
            if (StatusCode.IsGood(result.StatusCode))
            {
                await CallAsync(m_admin, m_appRole, remove, Variant.From(applicationUri)).ConfigureAwait(false);
            }
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        private async Task AssertAddEndpointInvalidAsync(string endpointUrl)
        {
            NodeId add = await RequireRoleMethodAsync(m_appRole, "AddEndpoint").ConfigureAwait(false);
            NodeId remove = await RequireRoleMethodAsync(m_appRole, "RemoveEndpoint").ConfigureAwait(false);
            var endpoint = new EndpointType { EndpointUrl = endpointUrl };
            CallMethodResult result = await CallAsync(m_admin, m_appRole, add, Variant.FromStructure(endpoint))
                .ConfigureAwait(false);
            if (StatusCode.IsGood(result.StatusCode))
            {
                await CallAsync(m_admin, m_appRole, remove, Variant.FromStructure(endpoint)).ConfigureAwait(false);
            }
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument), $"'{endpointUrl}'");
        }

        private static void AssertWrongArgumentType(CallMethodResult result)
        {
            Assert.That(result.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadInvalidArgument).Or.EqualTo(StatusCodes.BadTypeMismatch));
            if (result.StatusCode == StatusCodes.BadInvalidArgument && result.InputArgumentResults.Count > 0)
            {
                Assert.That(result.InputArgumentResults[0].Code, Is.EqualTo(StatusCodes.BadTypeMismatch));
            }
        }

        private static IdentityMappingRuleType Rule(IdentityCriteriaType type, string criteria)
        {
            return new IdentityMappingRuleType { CriteriaType = type, Criteria = criteria };
        }

        private static EndpointType Endpoint(string url)
        {
            return new EndpointType { EndpointUrl = url };
        }

        private static string RandomString(int length)
        {
            var random = new Random(4096);
            var sb = new StringBuilder(length);
            const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!$%&()*+,;= ";
            for (int i = 0; i < length; i++)
            {
                sb.Append(chars[random.Next(chars.Length)]);
            }
            return sb.ToString();
        }
    }
}
