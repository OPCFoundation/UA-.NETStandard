// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using static Opc.Ua.InformationModel.Tests.ComplianceEventHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the Address Space User Access Level Base,
    /// UserWriteMask, UserWriteMask Multilevel, WriteMask, Atomicity and Full Array Only
    /// conformance units. The reference server defines the users <c>user1</c>,
    /// <c>user2</c> (AuthenticatedUser) and <c>sysadmin</c> (SecurityAdmin), and the
    /// <c>AccessRights</c> folder holds variables whose RolePermissions grant access to one
    /// role only. Every value or attribute written is written back afterwards.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("AddressSpaceAccess")]
    public class AddressSpaceAccessComplianceTests : TestFixture
    {
        [Test]
        [Property("Compliance", "Address Space User Access Level Base | 001")]
        public async Task MultipleUsersAreDefinedAsync()
        {
            foreach ((string user, string password) in s_users)
            {
                ISession session = await ConnectUserAsync(user, password).ConfigureAwait(false);
                try
                {
                    Assert.That(session.Connected, Is.True, user);
                    Assert.That(session.Identity.DisplayName, Is.EqualTo(user));
                }
                finally
                {
                    await CloseAsync(session).ConfigureAwait(false);
                }
            }

            ServiceResultException? rejected = null;
            try
            {
                ISession invalid = await ConnectUserAsync("user1", "wrong-password").ConfigureAwait(false);
                await CloseAsync(invalid).ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                rejected = ex;
            }
            Assert.That(rejected, Is.Not.Null, "A wrong password must be rejected.");
            Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied).Or
                .EqualTo(StatusCodes.BadIdentityTokenRejected).Or.EqualTo(StatusCodes.BadIdentityTokenInvalid));
        }

        [Test]
        [Property("Compliance", "Address Space User Access Level Base | 002")]
        public async Task UserAccessLevelIsAppliedPerUserAsync()
        {
            foreach ((string user, string password) in s_users.Take(2))
            {
                ISession session = await ConnectUserAsync(user, password).ConfigureAwait(false);
                try
                {
                    var restricted = new List<NodeId>();
                    foreach (NodeId variable in await AccessRightsVariablesAsync(session).ConfigureAwait(false))
                    {
                        ArrayOf<DataValue> levels = await ReadAttributesAsync(session, variable,
                            Attributes.AccessLevel, Attributes.UserAccessLevel).ConfigureAwait(false);
                        if (StatusCode.IsGood(levels[0].StatusCode) &&
                            StatusCode.IsGood(levels[1].StatusCode) &&
                            levels[0].GetValue<byte>(0) != levels[1].GetValue<byte>(0))
                        {
                            restricted.Add(variable);
                        }
                    }
                    Assert.That(restricted, Is.Not.Empty,
                        $"{user}: no Variable whose UserAccessLevel differs from AccessLevel.");

                    // the user rights are enforced: the RW_NotUser variable is read-only for the user.
                    NodeId notUser = RefNode(session, "AccessRights_AccessAll_RW_NotUser");
                    Assert.That(restricted, Does.Contain(notUser));
                    DataValue value = await ReadAttributeAsync(session, notUser, Attributes.Value).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, "UserAccessLevel grants CurrentRead");
                    StatusCode write = await WriteAttributeAsync(
                        session, notUser, Attributes.Value, value.WrappedValue).ConfigureAwait(false);
                    Assert.That(write.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied),
                        "UserAccessLevel denies CurrentWrite");

                    // the variable restricted to the AuthenticatedUser role is accessible for the user.
                    byte authenticated = (await ReadAttributeAsync(session,
                        RefNode(session, "AccessRights_RolePermissions_AuthenticatedUser"),
                        Attributes.UserAccessLevel).ConfigureAwait(false)).GetValue<byte>(0);
                    Assert.That(authenticated & AccessLevels.CurrentReadOrWrite,
                        Is.EqualTo(AccessLevels.CurrentReadOrWrite), $"{user}: AuthenticatedUser variable");
                }
                finally
                {
                    await CloseAsync(session).ConfigureAwait(false);
                }
            }

            // the same variable is not accessible for an anonymous user.
            DataValue anonymous = await ReadAttributeAsync(Session,
                RefNode(Session, "AccessRights_RolePermissions_AuthenticatedUser"), Attributes.Value)
                .ConfigureAwait(false);
            Assert.That(anonymous.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        [Property("Compliance", "Address Space User Access Level Base | 003")]
        [Property("Compliance", "Runtime Changes | 003")]
        public async Task ConfiguredUserAccessRightsAreAppliedAsync()
        {
            NodeId node = RefNode(Session, "AccessRights_RolePermissions_ConfigureAdmin");
            Assert.That(await ReadUserAccessLevelAsync("user2", node).ConfigureAwait(false), Is.Null,
                "user2 must not have access before the configuration.");

            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            Assert.That(admin, Is.Not.Null, "No endpoint with UserName authentication.");
            var rule = new IdentityMappingRuleType
            {
                CriteriaType = IdentityCriteriaType.UserName,
                Criteria = "user2"
            };
            try
            {
                // configure: map user2 to the ConfigureAdmin role, which the node is restricted to.
                StatusCode added = await CallRoleMethodAsync(admin,
                    MethodIds.WellKnownRole_ConfigureAdmin_AddIdentity, rule).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(added), Is.True, $"AddIdentity: {added}");

                byte? configured = await ReadUserAccessLevelAsync("user2", node).ConfigureAwait(false);
                Assert.That(configured, Is.Not.Null, "user2 has no access after the configuration.");
                Assert.That(configured!.Value & AccessLevels.CurrentReadOrWrite,
                    Is.EqualTo(AccessLevels.CurrentReadOrWrite));
                Assert.That(await ReadUserAccessLevelAsync("user1", node).ConfigureAwait(false), Is.Null,
                    "user1 was not configured and must not have access.");
            }
            finally
            {
                await CallRoleMethodAsync(admin,
                    MethodIds.WellKnownRole_ConfigureAdmin_RemoveIdentity, rule).ConfigureAwait(false);
                await CloseAsync(admin).ConfigureAwait(false);
            }
            Assert.That(await ReadUserAccessLevelAsync("user2", node).ConfigureAwait(false), Is.Null,
                "user2 still has access after the configuration was removed.");
        }

        [Test]
        [Property("Compliance", "Address Space UserWriteMask | 005")]
        public async Task WriteAllAttributesPerUserWriteMaskAsync()
        {
            List<NodeId> nodes = await NodesToWalkAsync().ConfigureAwait(false);
            int checkedNodes = 0;
            foreach (NodeId node in nodes)
            {
                ArrayOf<DataValue> header = await ReadAttributesAsync(Session, node,
                    Attributes.NodeClass, Attributes.WriteMask, Attributes.UserWriteMask).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(header[0].StatusCode), Is.True, $"NodeClass of {node}");
                if (!StatusCode.IsGood(header[1].StatusCode) || !StatusCode.IsGood(header[2].StatusCode))
                {
                    continue;
                }
                var nodeClass = (NodeClass)header[0].GetValue(0);
                uint userWriteMask = header[2].GetValue(0u);
                uint[] attributeIds = s_attributesByNodeClass[nodeClass];
                ArrayOf<DataValue> current = await ReadAttributesAsync(Session, node, attributeIds)
                    .ConfigureAwait(false);
                var writes = new List<WriteValue>();
                var bits = new List<uint>();
                for (int i = 0; i < attributeIds.Length; i++)
                {
                    if (!StatusCode.IsGood(current[i].StatusCode))
                    {
                        continue;
                    }
                    writes.Add(new WriteValue
                    {
                        NodeId = node,
                        AttributeId = attributeIds[i],
                        Value = new DataValue(current[i].WrappedValue)
                    });
                    bits.Add(MaskBit(attributeIds[i], nodeClass));
                }
                WriteResponse response = await Session.WriteAsync(
                    null, writes.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
                for (int i = 0; i < writes.Count; i++)
                {
                    StatusCode result = response.Results[i];
                    string attribute = Attributes.GetBrowseName(writes[i].AttributeId);
                    if ((userWriteMask & bits[i]) != 0)
                    {
                        Assert.That(StatusCode.IsGood(result) ||
                            result == StatusCodes.BadNotWritable ||
                            result == StatusCodes.BadUserAccessDenied, Is.True,
                            $"{node}.{attribute} (writable per UserWriteMask): {result}");
                    }
                    else
                    {
                        Assert.That(result == StatusCodes.BadNotWritable || result == StatusCodes.BadUserAccessDenied,
                            Is.True, $"{node}.{attribute} (not writable per UserWriteMask): {result}");
                    }
                }
                checkedNodes++;
            }
            Assert.That(checkedNodes, Is.GreaterThan(10), "Too few nodes expose WriteMask/UserWriteMask.");
        }

        [Test]
        [Property("Compliance", "Address Space UserWriteMask | 006")]
        public async Task WriteNodeWithPerUserPermissionsAsync()
        {
            ISession user1 = await ConnectUserAsync("user1", "password").ConfigureAwait(false);
            try
            {
                NodeId node = RefNode(user1, "AccessRights_RolePermissions_AuthenticatedUser");
                DataValue original = await ReadAttributeAsync(user1, node, Attributes.Value).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(original.StatusCode), Is.True);

                // the user with access (AuthenticatedUser role) writes the Value.
                StatusCode granted = await WriteAttributeAsync(user1, node, Attributes.Value,
                    Variant.From((short)(original.GetValue<short>(0) ^ 1))).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(granted) || granted == StatusCodes.BadNotWritable, Is.True,
                    $"user1 Value: {granted}");
                await WriteAttributeAsync(user1, node, Attributes.Value, original.WrappedValue).ConfigureAwait(false);

                // the anonymous user without access is rejected for every attribute.
                foreach (uint attributeId in new[] { Attributes.Value, Attributes.DisplayName, Attributes.Description })
                {
                    Variant value = attributeId == Attributes.Value
                        ? original.WrappedValue
                        : Variant.From(new LocalizedText("en", "compliance"));
                    StatusCode denied = await WriteAttributeAsync(Session, node, attributeId, value)
                        .ConfigureAwait(false);
                    Assert.That(denied == StatusCodes.BadUserAccessDenied || denied == StatusCodes.BadNotWritable,
                        Is.True, $"anonymous {Attributes.GetBrowseName(attributeId)}: {denied}");
                }
            }
            finally
            {
                await CloseAsync(user1).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space UserWriteMask | Err-003")]
        public async Task WriteNotWritableAttributesPerUserWriteMaskAsync()
        {
            NodeId node = ToNodeId(Constants.ScalarStaticInt32);
            await WriteMaskedAttributesAsync(node, Attributes.UserWriteMask, writable: false).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Address Space UserWriteMask Multilevel | 001")]
        public async Task UserWriteMaskMultilevelAsync()
        {
            ISession user1 = await ConnectUserAsync("user1", "password").ConfigureAwait(false);
            try
            {
                // a node without RolePermissions: the UserWriteMask of user1 allows DisplayName.
                NodeId open = ToNodeId(Constants.ScalarStaticInt32);
                ArrayOf<DataValue> openBefore = await ReadAttributesAsync(user1, open,
                    Attributes.UserWriteMask, Attributes.DisplayName).ConfigureAwait(false);
                Assert.That(openBefore[0].GetValue(0u) & (uint)AttributeWriteMask.DisplayName, Is.Not.Zero,
                    "user1 UserWriteMask allows DisplayName of the unrestricted node");
                StatusCode granted = await WriteAttributeAsync(user1, open, Attributes.DisplayName,
                    openBefore[1].WrappedValue).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(granted), Is.True, $"user1 DisplayName: {granted}");

                // the RolePermissions of the restricted node grant user1 no WriteAttribute
                // permission, which the UserWriteMask reflects (OPC 10000-3 8.55).
                NodeId node = RefNode(user1, "AccessRights_RolePermissions_AuthenticatedUser");
                ArrayOf<DataValue> before = await ReadAttributesAsync(user1, node,
                    Attributes.WriteMask, Attributes.UserWriteMask, Attributes.DisplayName).ConfigureAwait(false);
                Assert.That(before[0].GetValue(0u) & (uint)AttributeWriteMask.DisplayName, Is.Not.Zero,
                    "WriteMask allows DisplayName");
                Assert.That(before[1].GetValue(0u) & (uint)AttributeWriteMask.DisplayName, Is.Zero,
                    "user1 UserWriteMask must not allow DisplayName without the WriteAttribute permission");
                StatusCode restricted = await WriteAttributeAsync(user1, node, Attributes.DisplayName,
                    before[2].WrappedValue).ConfigureAwait(false);
                Assert.That(restricted == StatusCodes.BadUserAccessDenied || restricted == StatusCodes.BadNotWritable,
                    Is.True, $"user1 DisplayName: {restricted}");

                StatusCode denied = await WriteAttributeAsync(Session, node, Attributes.DisplayName,
                    before[2].WrappedValue).ConfigureAwait(false);
                Assert.That(denied == StatusCodes.BadUserAccessDenied || denied == StatusCodes.BadNotWritable,
                    Is.True, $"anonymous DisplayName: {denied}");
            }
            finally
            {
                await CloseAsync(user1).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space WriteMask | 001")]
        public async Task WriteWritableAttributesPerWriteMaskAsync()
        {
            NodeId node = ToNodeId(Constants.ScalarStaticInt32);
            await WriteMaskedAttributesAsync(node, Attributes.WriteMask, writable: true, changeValue: true)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Address Space WriteMask | 002")]
        public async Task WriteNotWritableAttributesPerWriteMaskAsync()
        {
            NodeId node = ToNodeId(Constants.ScalarStaticInt32);
            await WriteMaskedAttributesAsync(node, Attributes.WriteMask, writable: false).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Address Space WriteMask | Err-004")]
        public async Task WriteCurrentValuesToMaskedAttributesAsync()
        {
            NodeId node = ToNodeId(Constants.ScalarStaticInt32);
            foreach (uint mask in new[] { Attributes.WriteMask, Attributes.UserWriteMask })
            {
                ArrayOf<DataValue> masks = await ReadAttributesAsync(Session, node, mask).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(masks[0].StatusCode), Is.True);
                uint[] attributeIds = AttributesIn(masks[0].GetValue(0u), NodeClass.Variable);
                Assert.That(attributeIds, Is.Not.Empty, "The static scalar must have writable attributes.");
                ArrayOf<DataValue> current = await ReadAttributesAsync(Session, node, attributeIds)
                    .ConfigureAwait(false);
                for (int i = 0; i < attributeIds.Length; i++)
                {
                    StatusCode result = await WriteAttributeAsync(
                        Session, node, attributeIds[i], current[i].WrappedValue).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(result), Is.True,
                        $"{Attributes.GetBrowseName(mask)} {Attributes.GetBrowseName(attributeIds[i])}: {result}");
                }
            }
        }

        /// <summary>
        /// Each write permission controls its own bits of the UserWriteMask (OPC 10000-3 8.55),
        /// and Read, the initial notification and a change notification report the same mask.
        /// </summary>
        [TestCase(PermissionType.WriteAttribute,
            AttributeWriteMask.DisplayName | AttributeWriteMask.Description)]
        [TestCase(PermissionType.WriteHistorizing, AttributeWriteMask.Historizing)]
        [TestCase(PermissionType.WriteRolePermissions, AttributeWriteMask.RolePermissions)]
        [TestCase(PermissionType.Write, AttributeWriteMask.ValueForVariableType)]
        public async Task UserWriteMaskFollowsPermissionInReadAndPublishAsync(
            PermissionType denied, AttributeWriteMask cleared)
        {
            const AttributeWriteMask fullMask = AttributeWriteMask.DisplayName |
                AttributeWriteMask.Description |
                AttributeWriteMask.Historizing |
                AttributeWriteMask.RolePermissions |
                AttributeWriteMask.ValueForVariableType;
            const PermissionType allPermissions = PermissionType.Browse |
                PermissionType.Read |
                PermissionType.Write |
                PermissionType.WriteAttribute |
                PermissionType.WriteHistorizing |
                PermissionType.WriteRolePermissions;
            NodeId nodeId = RefNode(Session, "AccessRights_RolePermissions_AuthenticatedUser");
            Server.IServerInternal server = ReferenceServer.CurrentInstance;
            NodeState node = (await server.NodeManager.FindNodeInAddressSpaceAsync(nodeId).ConfigureAwait(false))!;
            AttributeWriteMask writeMask = node.WriteMask;
            AttributeWriteMask userWriteMask = node.UserWriteMask;
            ArrayOf<RolePermissionType> rolePermissions = node.RolePermissions;

            void Apply(PermissionType permissions)
            {
                node.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_AuthenticatedUser,
                        Permissions = (uint)permissions
                    }
                ];
                node.UpdateChangeMasks(NodeStateChangeMasks.NonValue);
                node.ClearChangeMasks(server.DefaultSystemContext, false);
            }

            ISession user1 = await ConnectUserAsync("user1", "password").ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                node.WriteMask = fullMask;
                node.UserWriteMask = fullMask;
                Apply(allPermissions);
                Assert.That(await ReadMaskAsync().ConfigureAwait(false), Is.EqualTo(fullMask), "Read, all granted");

                subscriptionId = await CreateSubscriptionAsync(user1).ConfigureAwait(false);
                await CreateGoodItemsAsync(user1, subscriptionId, MaskItem(1)).ConfigureAwait(false);
                await ExpectNotificationAsync(1, fullMask).ConfigureAwait(false);

                Apply(allPermissions & ~denied);
                AttributeWriteMask expected = fullMask & ~cleared;
                Assert.That(await ReadMaskAsync().ConfigureAwait(false), Is.EqualTo(expected), "Read, one denied");
                await ExpectNotificationAsync(1, expected).ConfigureAwait(false);

                await CreateGoodItemsAsync(user1, subscriptionId, MaskItem(2)).ConfigureAwait(false);
                await ExpectNotificationAsync(2, expected).ConfigureAwait(false);
            }
            finally
            {
                node.WriteMask = writeMask;
                node.UserWriteMask = userWriteMask;
                node.RolePermissions = rolePermissions;
                node.ClearChangeMasks(server.DefaultSystemContext, false);
                await DeleteSubscriptionAsync(user1, subscriptionId).ConfigureAwait(false);
                await CloseAsync(user1).ConfigureAwait(false);
            }

            MonitoredItemCreateRequest MaskItem(uint handle)
            {
                MonitoredItemCreateRequest item = ValueItem(nodeId, handle);
                item.ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.UserWriteMask };
                return item;
            }

            async Task<AttributeWriteMask> ReadMaskAsync()
            {
                DataValue value = await ReadAttributeAsync(user1, nodeId, Attributes.UserWriteMask)
                    .ConfigureAwait(false);
                return (AttributeWriteMask)value.GetValue(0u);
            }

            // the first notification of the item must carry the expected mask.
            async Task ExpectNotificationAsync(uint handle, AttributeWriteMask expected)
            {
                var changes = new List<(uint Handle, DataValue Value)>();
                var acks = new List<SubscriptionAcknowledgement>();
                for (int i = 0; i < 50 && !changes.Any(c => c.Handle == handle); i++)
                {
                    await PublishOnceAsync(user1, acks, null, changes).ConfigureAwait(false);
                }
                Assert.That(changes.Where(c => c.Handle == handle).Select(c => (AttributeWriteMask)c.Value.GetValue(0u)),
                    Is.Not.Empty.And.All.EqualTo(expected), $"Publish, item {handle}");
            }
        }

        /// <summary>
        /// A type node stays readable regardless of its AccessRestrictions, but is not writable over an
        /// unsecured channel: Read and the notifications report the same empty UserWriteMask.
        /// </summary>
        [Test]
        public async Task UserWriteMaskOfTypeNodeFollowsAccessRestrictionsInReadAndPublishAsync()
        {
            const AttributeWriteMask fullMask = AttributeWriteMask.DisplayName | AttributeWriteMask.RolePermissions;
            NodeId nodeId = ObjectTypeIds.FolderType;
            Server.IServerInternal server = ReferenceServer.CurrentInstance;
            NodeState node = (await server.NodeManager.FindNodeInAddressSpaceAsync(nodeId).ConfigureAwait(false))!;
            AttributeWriteMask writeMask = node.WriteMask;
            AttributeWriteMask userWriteMask = node.UserWriteMask;
            ArrayOf<RolePermissionType> rolePermissions = node.RolePermissions;
            AccessRestrictionType? accessRestrictions = node.AccessRestrictions;

            ISession session = await ClientFixture.ConnectAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                Assert.That(session.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None));
                node.WriteMask = fullMask;
                node.UserWriteMask = fullMask;
                node.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_Anonymous,
                        Permissions = (uint)(PermissionType.Browse |
                            PermissionType.Read |
                            PermissionType.WriteAttribute |
                            PermissionType.WriteRolePermissions)
                    }
                ];
                Apply(AccessRestrictionType.None);
                Assert.That(await ReadMaskAsync().ConfigureAwait(false), Is.EqualTo(fullMask), "Read, unrestricted");

                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                await CreateGoodItemsAsync(session, subscriptionId, MaskItem(1)).ConfigureAwait(false);
                await ExpectNotificationAsync(1, fullMask).ConfigureAwait(false);

                Apply(AccessRestrictionType.SigningRequired);
                Assert.That(await ReadMaskAsync().ConfigureAwait(false),
                    Is.EqualTo(AttributeWriteMask.None), "Read, restricted");
                await ExpectNotificationAsync(1, AttributeWriteMask.None).ConfigureAwait(false);

                await CreateGoodItemsAsync(session, subscriptionId, MaskItem(2)).ConfigureAwait(false);
                await ExpectNotificationAsync(2, AttributeWriteMask.None).ConfigureAwait(false);
            }
            finally
            {
                node.WriteMask = writeMask;
                node.UserWriteMask = userWriteMask;
                node.RolePermissions = rolePermissions;
                node.AccessRestrictions = accessRestrictions;
                node.ClearChangeMasks(server.DefaultSystemContext, false);
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }

            void Apply(AccessRestrictionType restrictions)
            {
                node.AccessRestrictions = restrictions;
                node.UpdateChangeMasks(NodeStateChangeMasks.NonValue);
                node.ClearChangeMasks(server.DefaultSystemContext, false);
            }

            MonitoredItemCreateRequest MaskItem(uint handle)
            {
                MonitoredItemCreateRequest item = ValueItem(nodeId, handle);
                item.ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.UserWriteMask };
                return item;
            }

            async Task<AttributeWriteMask> ReadMaskAsync()
            {
                DataValue value = await ReadAttributeAsync(session, nodeId, Attributes.UserWriteMask)
                    .ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                return (AttributeWriteMask)value.GetValue(0u);
            }

            async Task ExpectNotificationAsync(uint handle, AttributeWriteMask expected)
            {
                var changes = new List<(uint Handle, DataValue Value)>();
                var acks = new List<SubscriptionAcknowledgement>();
                for (int i = 0; i < 50 && !changes.Any(c => c.Handle == handle); i++)
                {
                    await PublishOnceAsync(session, acks, null, changes).ConfigureAwait(false);
                }
                DataValue[] values = [.. changes.Where(c => c.Handle == handle).Select(c => c.Value)];
                Assert.That(values.Select(v => v.StatusCode), Is.Not.Empty.And.All.EqualTo(StatusCodes.Good));
                Assert.That(values.Select(v => (AttributeWriteMask)v.GetValue(0u)),
                    Is.All.EqualTo(expected), $"Publish, item {handle}");
            }
        }

        [Test]
        [Property("Compliance", "Address Space Atomicity | 002")]
        public async Task AtomicWriteHasNoPartialUpdatesAsync()
        {
            NodeId node = ToNodeId(Constants.ScalarStaticArrayInt32);
            DataValue accessLevelEx = await ReadAttributeAsync(Session, node, Attributes.AccessLevelEx)
                .ConfigureAwait(false);
            uint flags = accessLevelEx.GetValue(0u);
            Assert.That(flags & ((uint)AccessLevelExType.NonatomicRead | (uint)AccessLevelExType.NonatomicWrite),
                Is.Zero, "The node must be atomic (NonatomicRead/NonatomicWrite not set).");

            DataValue original = await ReadAttributeAsync(Session, node, Attributes.Value).ConfigureAwait(false);
            Assert.That(original.WrappedValue.TryGetValue(out ArrayOf<int> before), Is.True);
            int[] oldValues = before.ToArray()!;
            int[] newValues = oldValues.Select(v => unchecked(v + 1)).ToArray();

            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                await CreateGoodItemsAsync(session, subscriptionId, ValueItem(node, 1)).ConfigureAwait(false);

                StatusCode write = await WriteAttributeAsync(
                    Session, node, Attributes.Value, Variant.From(newValues)).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(write), Is.True, $"Write: {write}");

                DataValue readBack = await ReadAttributeAsync(Session, node, Attributes.Value).ConfigureAwait(false);
                Assert.That(readBack.WrappedValue.TryGetValue(out ArrayOf<int> written), Is.True);
                Assert.That(written.ToArray(), Is.EqualTo(newValues), "New value written to the data source.");

                var dataChanges = new List<(uint Handle, DataValue Value)>();
                var acks = new List<SubscriptionAcknowledgement>();
                for (int i = 0; i < 50 && !dataChanges.Any(d => IsArray(d.Value, newValues)); i++)
                {
                    await PublishOnceAsync(session, acks, null, dataChanges).ConfigureAwait(false);
                }
                Assert.That(dataChanges.Any(d => IsArray(d.Value, newValues)), Is.True, "New value notified.");
                foreach ((uint _, DataValue value) in dataChanges)
                {
                    Assert.That(IsArray(value, oldValues) || IsArray(value, newValues), Is.True,
                        "Partial update observed.");
                }
            }
            finally
            {
                await WriteAttributeAsync(Session, node, Attributes.Value, original.WrappedValue).ConfigureAwait(false);
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Full Array Only | 001")]
        public async Task IndexRangeWriteOnArraysWithoutWriteFullArrayOnlyAsync()
        {
            NodeId arrays = RefNode(Session, "Scalar_Static_Arrays");
            int written = 0;
            foreach (ReferenceDescription r in await BrowseAsync(
                Session, arrays, ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false))
            {
                if (r.NodeClass != NodeClass.Variable)
                {
                    continue;
                }
                NodeId node = ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris);
                ArrayOf<DataValue> attributes = await ReadAttributesAsync(Session, node,
                    Attributes.UserAccessLevel, Attributes.AccessLevelEx, Attributes.ValueRank).ConfigureAwait(false);
                byte userAccessLevel = attributes[0].GetValue<byte>(0);
                if ((userAccessLevel & AccessLevels.CurrentReadOrWrite) != AccessLevels.CurrentReadOrWrite ||
                    attributes[2].GetValue(0) != ValueRanks.OneDimension)
                {
                    continue;
                }
                bool fullArrayOnly = (attributes[1].GetValue(0u) & (uint)AccessLevelExType.WriteFullArrayOnly) != 0;

                // write element 0 with its current value.
                DataValue element = await ReadIndexRangeAsync(node, "0").ConfigureAwait(false);
                if (!StatusCode.IsGood(element.StatusCode))
                {
                    continue;
                }
                StatusCode result = await WriteAttributeAsync(
                    Session, node, Attributes.Value, element.WrappedValue, "0").ConfigureAwait(false);
                if (fullArrayOnly)
                {
                    Assert.That(result.Code, Is.EqualTo(StatusCodes.BadWriteNotSupported), $"{node}: {result}");
                }
                else
                {
                    Assert.That(StatusCode.IsGood(result), Is.True, $"{node}: {result}");
                }
                written++;
            }
            Assert.That(written, Is.GreaterThan(5), "Too few writable arrays found.");
        }

        private static readonly (string User, string Password)[] s_users =
        [
            ("user1", "password"),
            ("user2", "password1"),
            ("sysadmin", "demo")
        ];

        /// <summary>
        /// The attributes defined for each NodeClass, except Value (governed by AccessLevel)
        /// and the attributes no Write can apply (none).
        /// </summary>
        private static readonly Dictionary<NodeClass, uint[]> s_attributesByNodeClass = new()
        {
            [NodeClass.Object] = [.. Common(), Attributes.EventNotifier],
            [NodeClass.Variable] =
            [
                .. Common(), Attributes.DataType, Attributes.ValueRank, Attributes.ArrayDimensions,
                Attributes.AccessLevel, Attributes.UserAccessLevel, Attributes.MinimumSamplingInterval,
                Attributes.Historizing, Attributes.AccessLevelEx
            ],
            [NodeClass.Method] = [.. Common(), Attributes.Executable, Attributes.UserExecutable],
            [NodeClass.ObjectType] = [.. Common(), Attributes.IsAbstract],
            [NodeClass.VariableType] =
            [
                .. Common(), Attributes.Value, Attributes.DataType, Attributes.ValueRank,
                Attributes.ArrayDimensions, Attributes.IsAbstract
            ],
            [NodeClass.ReferenceType] =
            [
                .. Common(), Attributes.IsAbstract, Attributes.Symmetric, Attributes.InverseName
            ],
            [NodeClass.DataType] = [.. Common(), Attributes.IsAbstract],
            [NodeClass.View] = [.. Common(), Attributes.ContainsNoLoops, Attributes.EventNotifier]
        };

        private static uint[] Common()
        {
            return
            [
                Attributes.NodeId, Attributes.NodeClass, Attributes.BrowseName, Attributes.DisplayName,
                Attributes.Description, Attributes.WriteMask, Attributes.UserWriteMask
            ];
        }

        /// <summary>
        /// The WriteMask bit of an attribute (Part 3 8.60).
        /// </summary>
        private static uint MaskBit(uint attributeId, NodeClass nodeClass)
        {
            AttributeWriteMask bit = attributeId switch
            {
                Attributes.AccessLevel => AttributeWriteMask.AccessLevel,
                Attributes.ArrayDimensions => AttributeWriteMask.ArrayDimensions,
                Attributes.BrowseName => AttributeWriteMask.BrowseName,
                Attributes.ContainsNoLoops => AttributeWriteMask.ContainsNoLoops,
                Attributes.DataType => AttributeWriteMask.DataType,
                Attributes.Description => AttributeWriteMask.Description,
                Attributes.DisplayName => AttributeWriteMask.DisplayName,
                Attributes.EventNotifier => AttributeWriteMask.EventNotifier,
                Attributes.Executable => AttributeWriteMask.Executable,
                Attributes.Historizing => AttributeWriteMask.Historizing,
                Attributes.InverseName => AttributeWriteMask.InverseName,
                Attributes.IsAbstract => AttributeWriteMask.IsAbstract,
                Attributes.MinimumSamplingInterval => AttributeWriteMask.MinimumSamplingInterval,
                Attributes.NodeClass => AttributeWriteMask.NodeClass,
                Attributes.NodeId => AttributeWriteMask.NodeId,
                Attributes.Symmetric => AttributeWriteMask.Symmetric,
                Attributes.UserAccessLevel => AttributeWriteMask.UserAccessLevel,
                Attributes.UserExecutable => AttributeWriteMask.UserExecutable,
                Attributes.UserWriteMask => AttributeWriteMask.UserWriteMask,
                Attributes.ValueRank => AttributeWriteMask.ValueRank,
                Attributes.WriteMask => AttributeWriteMask.WriteMask,
                Attributes.Value when nodeClass == NodeClass.VariableType => AttributeWriteMask.ValueForVariableType,
                Attributes.AccessLevelEx => AttributeWriteMask.AccessLevelEx,
                _ => throw new ArgumentOutOfRangeException(nameof(attributeId))
            };
            return (uint)bit;
        }

        private static uint[] AttributesIn(uint mask, NodeClass nodeClass)
        {
            return s_attributesByNodeClass[nodeClass].Where(a => (mask & MaskBit(a, nodeClass)) != 0).ToArray();
        }

        private static bool IsArray(DataValue value, int[] expected)
        {
            return value.WrappedValue.TryGetValue(out ArrayOf<int> actual) &&
                actual.ToArray()!.SequenceEqual(expected);
        }

        /// <summary>
        /// Writes the attributes of a Variable whose bit in the given mask attribute is set
        /// (<paramref name="writable"/>) or clear, and checks the results.
        /// </summary>
        private async Task WriteMaskedAttributesAsync(NodeId node, uint maskAttribute, bool writable,
            bool changeValue = false)
        {
            DataValue maskValue = await ReadAttributeAsync(Session, node, maskAttribute).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(maskValue.StatusCode), Is.True);
            uint mask = maskValue.GetValue(0u);
            uint[] attributeIds = s_attributesByNodeClass[NodeClass.Variable]
                .Where(a => ((mask & MaskBit(a, NodeClass.Variable)) != 0) == writable)
                .ToArray();
            Assert.That(attributeIds, Is.Not.Empty);
            ArrayOf<DataValue> current = await ReadAttributesAsync(Session, node, attributeIds).ConfigureAwait(false);
            for (int i = 0; i < attributeIds.Length; i++)
            {
                Variant value = current[i].WrappedValue;
                if (changeValue && value.TryGetValue(out LocalizedText text))
                {
                    value = Variant.From(new LocalizedText(text.Locale, text.Text + " (compliance)"));
                }
                StatusCode result = await WriteAttributeAsync(Session, node, attributeIds[i], value)
                    .ConfigureAwait(false);
                string name = Attributes.GetBrowseName(attributeIds[i]);
                try
                {
                    if (writable)
                    {
                        Assert.That(StatusCode.IsGood(result) || result == StatusCodes.BadUserAccessDenied, Is.True,
                            $"{name} (writable): {result}");
                        if (StatusCode.IsGood(result) && changeValue)
                        {
                            DataValue readBack = await ReadAttributeAsync(Session, node, attributeIds[i])
                                .ConfigureAwait(false);
                            Assert.That(readBack.WrappedValue, Is.EqualTo(value), $"{name} read back");
                        }
                    }
                    else
                    {
                        Assert.That(result == StatusCodes.BadNotWritable || result == StatusCodes.BadUserAccessDenied,
                            Is.True, $"{name} (not writable): {result}");
                    }
                }
                finally
                {
                    if (StatusCode.IsGood(result) && changeValue)
                    {
                        await WriteAttributeAsync(Session, node, attributeIds[i], current[i].WrappedValue)
                            .ConfigureAwait(false);
                    }
                }
            }
        }

        private async Task<DataValue> ReadIndexRangeAsync(NodeId node, string indexRange)
        {
            ReadResponse response = await Session.ReadAsync(
                null, 0, TimestampsToReturn.Neither,
                new ReadValueId[]
                {
                    new() { NodeId = node, AttributeId = Attributes.Value, IndexRange = indexRange }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }

        /// <summary>
        /// The variables below the AccessRights folder (two levels).
        /// </summary>
        private static async Task<List<NodeId>> AccessRightsVariablesAsync(ISession session)
        {
            var variables = new List<NodeId>();
            foreach (ReferenceDescription folder in await BrowseAsync(
                session, RefNode(session, "AccessRights"), ReferenceTypeIds.Organizes).ConfigureAwait(false))
            {
                foreach (ReferenceDescription r in await BrowseAsync(session,
                    ExpandedNodeId.ToNodeId(folder.NodeId, session.NamespaceUris), ReferenceTypeIds.Organizes)
                    .ConfigureAwait(false))
                {
                    if (r.NodeClass == NodeClass.Variable)
                    {
                        variables.Add(ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris));
                    }
                }
            }
            return variables;
        }

        /// <summary>
        /// A sample of nodes of every NodeClass: standard nodes and the CTT static scalars.
        /// </summary>
        private async Task<List<NodeId>> NodesToWalkAsync()
        {
            var nodes = new List<NodeId>
            {
                ObjectIds.Server,
                ObjectIds.ObjectsFolder,
                ObjectIds.ViewsFolder,
                VariableIds.Server_ServerStatus,
                VariableIds.Server_ServerStatus_State,
                MethodIds.Server_GetMonitoredItems,
                ObjectTypeIds.BaseObjectType,
                VariableTypeIds.BaseDataVariableType,
                ReferenceTypeIds.HierarchicalReferences,
                DataTypeIds.Int32,
                RefNode(Session, "CTT")
            };
            foreach (ReferenceDescription r in (await BrowseAsync(Session, RefNode(Session, "Scalar_Static"),
                ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false)).Take(15))
            {
                nodes.Add(ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris));
            }
            return nodes;
        }

        private async Task<ISession> ConnectUserAsync(string user, string password)
        {
            return await ClientFixture.ConnectAsync(ServerUrl, SecurityPolicies.Basic256Sha256,
                userIdentity: new UserIdentity(user, System.Text.Encoding.UTF8.GetBytes(password)))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Opens a session as the user and reads the UserAccessLevel of the node; null if the
        /// user has no access to the node.
        /// </summary>
        private async Task<byte?> ReadUserAccessLevelAsync(string user, NodeId node)
        {
            string password = s_users.First(u => u.User == user).Password;
            ISession session = await ConnectUserAsync(user, password).ConfigureAwait(false);
            try
            {
                DataValue value = await ReadAttributeAsync(session, node, Attributes.UserAccessLevel)
                    .ConfigureAwait(false);
                if (value.StatusCode == StatusCodes.BadUserAccessDenied)
                {
                    return null;
                }
                Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, $"{user}: {value.StatusCode}");
                byte level = value.GetValue<byte>(0);
                return level == 0 ? null : level;
            }
            finally
            {
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        private static async Task<StatusCode> CallRoleMethodAsync(
            ISession session, NodeId methodId, IdentityMappingRuleType rule)
        {
            CallResponse response = await session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new() {
                        ObjectId = ObjectIds.WellKnownRole_ConfigureAdmin,
                        MethodId = methodId,
                        InputArguments = [Variant.FromStructure(rule)]
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0].StatusCode;
        }

        private static async Task CloseAsync(ISession session)
        {
            try
            {
                await session.CloseAsync(5000, true).ConfigureAwait(false);
            }
            finally
            {
                session.Dispose();
            }
        }
    }
}
