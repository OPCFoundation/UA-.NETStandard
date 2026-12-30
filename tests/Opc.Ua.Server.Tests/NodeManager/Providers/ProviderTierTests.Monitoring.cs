// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The attributes and the monitored items the host serves for a raw provider that answers
    /// only the Value attribute, and the hooks of a definition for monitored items.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        private const string SpeedPath = "Plant.Line.Station.Speed";
        private const string ReloadNamespaceUri = "urn:opcfoundation.org:tests:providers:reload";

        // the metadata of a raw node has no Description and no MinimumSamplingInterval, and the
        // NodeId and the BrowseName differ in the namespace.
        private static readonly uint[] s_sharedAttributes =
        [
            Attributes.NodeClass, Attributes.DisplayName, Attributes.WriteMask, Attributes.UserWriteMask,
            Attributes.IsAbstract, Attributes.Symmetric, Attributes.InverseName, Attributes.ContainsNoLoops,
            Attributes.EventNotifier, Attributes.Value, Attributes.DataType, Attributes.ValueRank,
            Attributes.ArrayDimensions, Attributes.AccessLevel, Attributes.UserAccessLevel,
            Attributes.Historizing, Attributes.Executable, Attributes.UserExecutable,
            Attributes.DataTypeDefinition, Attributes.RolePermissions, Attributes.UserRolePermissions,
            Attributes.AccessRestrictions, Attributes.AccessLevelEx
        ];

        private static readonly uint[] s_dimensions = [3];

        [Test]
        public async Task AttributesOfRawAndInMemoryTiersAgreeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            try
            {
                raw.Overlays[SpeedPath] = metadata => metadata.AccessLevel = AccessLevels.CurrentRead;
                foreach (string path in s_paths)
                {
                    foreach (uint attributeId in s_sharedAttributes)
                    {
                        DataValue expected = await ReadAttributeAsync(InMemoryId(path), attributeId)
                            .ConfigureAwait(false);
                        DataValue actual = await ReadAttributeAsync(raw.Id(path), attributeId).ConfigureAwait(false);
                        Assert.That(
                            (actual.StatusCode, actual.WrappedValue),
                            Is.EqualTo((expected.StatusCode, expected.WrappedValue)),
                            $"{Attributes.GetBrowseName(attributeId)} of {path}");
                    }
                }
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        [Test]
        public async Task HostAnswersAttributesFromTheMetadataAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id(SpeedPath);
            ArrayOf<RolePermissionType> permissions =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)(PermissionType.Browse | PermissionType.Read | PermissionType.ReadRolePermissions)
                }
            ];
            try
            {
                raw.Overlays[SpeedPath] = metadata =>
                {
                    metadata.ValueRank = ValueRanks.OneDimension;
                    metadata.ArrayDimensions = s_dimensions;
                    metadata.WriteMask = AttributeWriteMask.Description;
                    metadata.AccessRestrictions = AccessRestrictionType.ApplyRestrictionsToBrowse;
                    metadata.RolePermissions = permissions;
                    metadata.UserRolePermissions = permissions;
                };

                await ExpectAsync(speed, Attributes.NodeId, Variant.From(speed)).ConfigureAwait(false);
                await ExpectAsync(
                    speed, Attributes.BrowseName, Variant.From(new QualifiedName("Speed", raw.NamespaceIndex)))
                    .ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.ValueRank, Variant.From(ValueRanks.OneDimension))
                    .ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.ArrayDimensions, Variant.From(s_dimensions.ToArrayOf()))
                    .ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.WriteMask, Variant.From((uint)AttributeWriteMask.Description))
                    .ConfigureAwait(false);
                await ExpectAsync(
                    speed,
                    Attributes.AccessRestrictions,
                    Variant.From((ushort)AccessRestrictionType.ApplyRestrictionsToBrowse)).ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.RolePermissions, Variant.FromStructure(permissions))
                    .ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.UserRolePermissions, Variant.FromStructure(permissions))
                    .ConfigureAwait(false);
                await ExpectAsync(raw.Id("Tools.Echo"), Attributes.Executable, Variant.From(true)).ConfigureAwait(false);

                // the metadata has no member for the Description, and an Object has no DataType.
                DataValue description = await ReadAttributeAsync(speed, Attributes.Description).ConfigureAwait(false);
                Assert.That(description.StatusCode, Is.EqualTo(StatusCodes.BadAttributeIdInvalid));
                DataValue dataType = await ReadAttributeAsync(raw.Id("Plant"), Attributes.DataType).ConfigureAwait(false);
                Assert.That(dataType.StatusCode, Is.EqualTo(StatusCodes.BadAttributeIdInvalid));

                // a node the provider recognizes by the form of its id, but does not have.
                DataValue missing = await ReadAttributeAsync(raw.Id("Remote.Gone"), Attributes.NodeClass)
                    .ConfigureAwait(false);
                Assert.That(missing.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            }
            finally
            {
                raw.Overlays.Clear();
            }

            async Task ExpectAsync(NodeId nodeId, uint attributeId, Variant expected)
            {
                DataValue value = await ReadAttributeAsync(nodeId, attributeId).ConfigureAwait(false);
                string name = Attributes.GetBrowseName(attributeId);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good), name);
                Assert.That(value.WrappedValue, Is.EqualTo(expected), name);
            }
        }

        /// <summary>
        /// A provider does not have to describe the NodeClass: the node has the attributes of a variable.
        /// </summary>
        [Test]
        public async Task NodeWithoutANodeClassHasTheAttributesOfAVariableAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id(SpeedPath);
            raw.Overlays[SpeedPath] = metadata => metadata.NodeClass = NodeClass.Unspecified;
            try
            {
                DataValue dataType = await ReadAttributeAsync(speed, Attributes.DataType).ConfigureAwait(false);
                Assert.That(dataType.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(dataType.WrappedValue, Is.EqualTo(Variant.From(DataTypeIds.Double)));
                DataValue valueRank = await ReadAttributeAsync(speed, Attributes.ValueRank).ConfigureAwait(false);
                Assert.That(valueRank.WrappedValue, Is.EqualTo(Variant.From(ValueRanks.Scalar)));
                DataValue access = await ReadAttributeAsync(speed, Attributes.AccessLevel).ConfigureAwait(false);
                Assert.That(access.WrappedValue, Is.EqualTo(Variant.From(AccessLevels.CurrentReadOrWrite)));
                DataValue userAccess = await ReadAttributeAsync(speed, Attributes.UserAccessLevel)
                    .ConfigureAwait(false);
                Assert.That(userAccess.WrappedValue, Is.EqualTo(Variant.From(AccessLevels.CurrentReadOrWrite)));

                DataValue nodeClass = await ReadAttributeAsync(speed, Attributes.NodeClass).ConfigureAwait(false);
                Assert.That(nodeClass.WrappedValue, Is.EqualTo(Variant.From(NodeClass.Variable)));
                BrowseDescription variables = Describe(raw.Id("Plant.Line.Station"), BrowseDirection.Forward);
                variables.NodeClassMask = (uint)NodeClass.Variable;
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                BrowseResponse response = await m_server.BrowseAsync(
                    m_secureChannelContext, m_requestHeader, null, 0, [variables], RequestLifetime.None)
                    .ConfigureAwait(false);
                List<ReferenceDescription> references = response.Results[0].References.ToList();
                Assert.That(references, Has.Count.EqualTo(1));
                Assert.That(references[0].NodeId, Is.EqualTo(new ExpandedNodeId(speed)));
                Assert.That(references[0].NodeClass, Is.EqualTo(NodeClass.Variable));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        [Test]
        public async Task HostSamplesTheNodesOfARawProviderAsync()
        {
            DictionaryNodeProvider raw = m_server.ReadOnlyProvider.Inner;
            NodeId speed = raw.Id(SpeedPath);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(speed).ConfigureAwait(false);
                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));

                raw.SetValue(SpeedPath, Variant.From(43.0));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(43.0));

                // a change within the deadband is sampled, but not reported.
                Assert.That(
                    await client.ModifyAsync(item.MonitoredItemId, Deadband(DeadbandType.Absolute, 5)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                raw.SetValue(SpeedPath, Variant.From(45.0));
                await SampledAsync(raw).ConfigureAwait(false);
                raw.SetValue(SpeedPath, Variant.From(60.0));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(60.0));

                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Disabled).ConfigureAwait(false);
                await SamplingStoppedAsync(raw).ConfigureAwait(false);
                raw.SetValue(SpeedPath, Variant.From(61.0));

                // the first sample after enabling the item is always reported.
                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(61.0));

                await client.DeleteAsync(item.MonitoredItemId).ConfigureAwait(false);
                await SamplingStoppedAsync(raw).ConfigureAwait(false);
            }
            finally
            {
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// The attributes tell what the node allows and the User attributes what the user may do.
        /// A sampled item reports the status when the user loses the access.
        /// </summary>
        [Test]
        public async Task HostTellsTheAccessOfTheUserFromThatOfTheNodeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id(SpeedPath);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                Assert.That(
                    (await client.MonitorAsync(speed).ConfigureAwait(false)).StatusCode,
                    Is.EqualTo(StatusCodes.Good));
                Assert.That((await client.NextAsync().ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));

                raw.Overlays[SpeedPath] = metadata =>
                {
                    metadata.WriteMask = AttributeWriteMask.DisplayName;
                    metadata.UserAccessLevel = AccessLevels.None;
                    metadata.UserWriteMask = AttributeWriteMask.None;
                };
                raw.Overlays["Tools.Echo"] = metadata => metadata.UserExecutable = false;

                await ExpectAsync(speed, Attributes.AccessLevel, AccessLevels.CurrentReadOrWrite).ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.UserAccessLevel, AccessLevels.None).ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.WriteMask, (uint)AttributeWriteMask.DisplayName)
                    .ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.UserWriteMask, (uint)AttributeWriteMask.None).ConfigureAwait(false);
                await ExpectAsync(raw.Id("Tools.Echo"), Attributes.Executable, true).ConfigureAwait(false);
                await ExpectAsync(raw.Id("Tools.Echo"), Attributes.UserExecutable, false).ConfigureAwait(false);
                Assert.That(
                    (await client.NextAsync().ConfigureAwait(false)).StatusCode,
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));

                // a user never gets more than the node allows.
                raw.Overlays[SpeedPath] = metadata =>
                {
                    metadata.AccessLevel = AccessLevels.CurrentRead;
                    metadata.WriteMask = AttributeWriteMask.DisplayName;
                    metadata.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
                    metadata.UserWriteMask = AttributeWriteMask.DisplayName | AttributeWriteMask.Description;
                };
                raw.Overlays["Tools.Echo"] = metadata =>
                {
                    metadata.Executable = false;
                    metadata.UserExecutable = true;
                };

                await ExpectAsync(speed, Attributes.UserAccessLevel, AccessLevels.CurrentRead).ConfigureAwait(false);
                await ExpectAsync(speed, Attributes.UserWriteMask, (uint)AttributeWriteMask.DisplayName)
                    .ConfigureAwait(false);
                await ExpectAsync(raw.Id("Tools.Echo"), Attributes.UserExecutable, false).ConfigureAwait(false);
            }
            finally
            {
                raw.Overlays.Clear();
            }

            async Task ExpectAsync(NodeId nodeId, uint attributeId, Variant expected)
            {
                DataValue value = await ReadAttributeAsync(nodeId, attributeId).ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(value.WrappedValue, Is.EqualTo(expected), Attributes.GetBrowseName(attributeId));
            }
        }

        /// <summary>
        /// Every sample checks the permission the attribute needs: Read for the Value, Browse for
        /// the DisplayName.
        /// </summary>
        [Test]
        public async Task SamplesCheckThePermissionOfTheAttributeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id(SpeedPath);
            ArrayOf<NodeId> roles = [ObjectIds.WellKnownRole_Anonymous, ObjectIds.WellKnownRole_AuthenticatedUser];
            ArrayOf<RolePermissionType> browseOnly = roles.ToList()
                .ConvertAll(role => new RolePermissionType { RoleId = role, Permissions = (uint)PermissionType.Browse })
                .ToArrayOf();
            await using Subscriber value = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await using Subscriber name = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                Assert.That(
                    (await value.MonitorAsync(speed).ConfigureAwait(false)).StatusCode,
                    Is.EqualTo(StatusCodes.Good));
                Assert.That(
                    (await name.MonitorAsync(speed, null, Attributes.DisplayName).ConfigureAwait(false)).StatusCode,
                    Is.EqualTo(StatusCodes.Good));
                Assert.That((await value.NextAsync().ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That((await name.NextAsync().ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));

                raw.Overlays[SpeedPath] = metadata =>
                {
                    metadata.DisplayName = LocalizedText.From("Renamed");
                    metadata.RolePermissions = browseOnly;
                    metadata.UserRolePermissions = browseOnly;
                };

                Assert.That(
                    (await value.NextAsync().ConfigureAwait(false)).StatusCode,
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                DataValue renamed = await name.NextAsync().ConfigureAwait(false);
                Assert.That(renamed.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(renamed.WrappedValue, Is.EqualTo(Variant.From(LocalizedText.From("Renamed"))));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        [Test]
        public async Task PercentDeadbandOfARawProviderUsesTheEuRangeOfTheNodeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);

            // the range of Level is 200, so 10 % are 20.
            MonitoredItemCreateResult item = await client
                .MonitorAsync(raw.Id("Tools.Level"), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            raw.SetValue("Tools.Level", Variant.From(115.0));
            await SampledAsync(raw).ConfigureAwait(false);
            raw.SetValue("Tools.Level", Variant.From(125.0));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(125.0));
            raw.SetValue("Tools.Level", Variant.From(100.0));

            MonitoredItemCreateResult withoutRange = await client
                .MonitorAsync(raw.Id(SpeedPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(withoutRange.StatusCode, Is.EqualTo(StatusCodes.BadDeadbandFilterInvalid));

            // a provider can name the property with the URI of its namespace.
            raw.Refer(
                SpeedPath,
                ReferenceTypeIds.HasProperty,
                new ExpandedNodeId("Tools.Level.EURange", 0, ProviderTierTestServer.RawNamespaceUri, 0));
            try
            {
                MonitoredItemCreateResult withRange = await client
                    .MonitorAsync(raw.Id(SpeedPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
                Assert.That(withRange.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                raw.ForgetReferences(SpeedPath, ReferenceTypeIds.HasProperty);
            }
        }

        /// <summary>
        /// The queue of an item is never larger than the server allows.
        /// </summary>
        [Test]
        public async Task QueueSizeOfASampledItemFollowsTheLimitOfTheServerAsync()
        {
            uint limit = (uint)m_fixture.Config.ServerConfiguration!.MaxNotificationQueueSize;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);

            MonitoredItemCreateResult item = await client
                .MonitorAsync(m_server.RawProvider.Id(SpeedPath), queueSize: uint.MaxValue).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(item.RevisedQueueSize, Is.EqualTo(limit));

            Assert.That(await ModifyAsync(5).ConfigureAwait(false), Is.EqualTo(5));
            Assert.That(await ModifyAsync(uint.MaxValue).ConfigureAwait(false), Is.EqualTo(limit));

            async Task<uint> ModifyAsync(uint queueSize)
            {
                MonitoredItemModifyResult modified = await client
                    .ModifyItemAsync(item.MonitoredItemId, null, queueSize: queueSize).ConfigureAwait(false);
                Assert.That(modified.StatusCode, Is.EqualTo(StatusCodes.Good));
                return modified.RevisedQueueSize;
            }
        }

        /// <summary>
        /// A deadband applies to every numeric DataType, also to one of a provider, which the type tree of
        /// the server does not know. It is refused for any other type.
        /// </summary>
        [Test]
        public async Task DeadbandAppliesToTheNumericTypesOfAProviderAsync([Values] bool percent, [Values] bool modified)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            // the range of Level is 200, so both are 20 units.
            DataChangeFilter filter = percent ? Deadband(DeadbandType.Percent, 10) : Deadband(DeadbandType.Absolute, 20);
            try
            {
                foreach (string typeName in new[] { "Measurement", "Temperature", "Label", "Circular", "Unknown" })
                {
                    NodeId dataType = raw.Id(typeName);
                    Assert.That(m_server.CurrentInstance.TypeTree.IsKnown(dataType), Is.False);
                    raw.Overlays[LevelPath] = metadata => metadata.DataType = dataType;
                    await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
                    MonitoredItemCreateResult item = await client
                        .MonitorAsync(raw.Id(LevelPath), modified ? null : filter).ConfigureAwait(false);
                    StatusCode status = item.StatusCode;
                    if (modified)
                    {
                        Assert.That(status, Is.EqualTo(StatusCodes.Good));
                        status = await client.ModifyAsync(item.MonitoredItemId, filter).ConfigureAwait(false);
                    }
                    Assert.That(
                        status,
                        Is.EqualTo(typeName is "Measurement" or "Temperature"
                            ? StatusCodes.Good
                            : StatusCodes.BadFilterNotAllowed),
                        typeName);
                }
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// A user who may read a variable and its EURange does not have to be able to browse the variable. The host
        /// looks for the property, and not the user.
        /// </summary>
        [Test]
        public async Task PercentDeadbandNeedsNoPermissionToBrowseAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            raw.Overlays[LevelPath] = metadata => metadata.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)PermissionType.Read
                }
            ];
            try
            {
                MonitoredItemCreateResult item = await client
                    .MonitorAsync(raw.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// A deadband in percent would reveal the EURange to a user who may not read it.
        /// </summary>
        [Test]
        public async Task PercentDeadbandNeedsAnEuRangeTheUserMayReadAsync([Values] bool modified)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            DataChangeFilter filter = Deadband(DeadbandType.Percent, 10);
            Action<NodeMetadata>[] denials =
            [
                DenyNode,
                metadata => metadata.UserRolePermissions = DictionaryNodeProvider.SecretPermissions,
                metadata => metadata.AccessLevel = AccessLevels.CurrentWrite,
                metadata => metadata.UserAccessLevel = AccessLevels.CurrentWrite,
                metadata => metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired
            ];
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            uint itemId = modified
                ? (await client.MonitorAsync(raw.Id(LevelPath)).ConfigureAwait(false)).MonitoredItemId
                : 0;
            try
            {
                for (int ii = 0; ii < denials.Length; ii++)
                {
                    raw.Overlays[LevelRangePath] = denials[ii];
                    Assert.That(
                        await RequestAsync().ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.BadDeadbandFilterInvalid),
                        $"Denial {ii}");
                }
            }
            finally
            {
                raw.Overlays.Clear();
            }
            Assert.That(await RequestAsync().ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));

            async Task<StatusCode> RequestAsync()
            {
                return modified
                    ? await client.ModifyAsync(itemId, filter).ConfigureAwait(false)
                    : (await client.MonitorAsync(raw.Id(LevelPath), filter).ConfigureAwait(false)).StatusCode;
            }
        }

        [Test]
        public async Task HostRefusesItemsThatCannotBeSampledAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id(SpeedPath);
            var aggregate = new AggregateFilter
            {
                AggregateType = ObjectIds.AggregateFunction_Average,
                ProcessingInterval = 1000,
                StartTime = DateTimeUtc.Now,
                AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
            };
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);

            await RefusedAsync(raw.Id("Plant"), Attributes.Value, null, StatusCodes.BadAttributeIdInvalid)
                .ConfigureAwait(false);
            await RefusedAsync(speed, Attributes.Description, null, StatusCodes.BadAttributeIdInvalid)
                .ConfigureAwait(false);
            await RefusedAsync(raw.Id("Remote.Gone"), Attributes.Value, null, StatusCodes.BadNodeIdUnknown)
                .ConfigureAwait(false);
            await RefusedAsync(raw.Id("Plant.Line.Secret"), Attributes.DisplayName, null, StatusCodes.BadUserAccessDenied)
                .ConfigureAwait(false);
            await RefusedAsync(speed, Attributes.Value, aggregate, StatusCodes.BadMonitoredItemFilterUnsupported)
                .ConfigureAwait(false);
            await RefusedAsync(
                speed, Attributes.DisplayName, Deadband(DeadbandType.Absolute, 5), StatusCodes.BadFilterNotAllowed)
                .ConfigureAwait(false);

            MonitoredItemCreateResult item = await client.MonitorAsync(speed).ConfigureAwait(false);
            Assert.That(
                await client.ModifyAsync(item.MonitoredItemId, aggregate).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));
            try
            {
                // the item is created, and reports that its variable is not readable.
                raw.Overlays[SpeedPath] = metadata => metadata.AccessLevel = AccessLevels.CurrentWrite;
                await using Subscriber other = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
                MonitoredItemCreateResult unreadable = await other.MonitorAsync(speed).ConfigureAwait(false);
                Assert.That(unreadable.StatusCode, Is.EqualTo(StatusCodes.Good));
                DataValue value = await other.NextAsync().ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));

                raw.Overlays[SpeedPath] = _ => throw new ServiceResultException(StatusCodes.BadNoCommunication);
                Assert.That(
                    await client.ModifyAsync(item.MonitoredItemId, null).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadNoCommunication));
            }
            finally
            {
                raw.Overlays.Clear();
            }

            async Task RefusedAsync(NodeId nodeId, uint attributeId, MonitoringFilter? filter, StatusCode expected)
            {
                MonitoredItemCreateResult result = await client
                    .MonitorAsync(nodeId, filter, attributeId).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(expected), $"{nodeId} {attributeId}");
            }
        }

        /// <summary>
        /// The test server has no factory for durable queues, so the queues are regular ones.
        /// </summary>
        [Test]
        public async Task HostRestoresStoredItemsAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            IStoredMonitoredItem[] stored = [StoreItem(raw.Id(SpeedPath), 1), StoreItem(raw.Id("Gone"), 2)];
            IMonitoredItem[] items = new IMonitoredItem[2];

            await host.RestoreMonitoredItemsAsync(stored, items, new UserIdentity()).ConfigureAwait(false);

            Assert.That(stored[0].IsRestored, Is.True);
            Assert.That(items[0].NodeId, Is.EqualTo(raw.Id(SpeedPath)));
            Assert.That(stored[1].IsRestored, Is.False);
            Assert.That(items[1], Is.Null);
            await SampledAsync(raw).ConfigureAwait(false);

            MonitoredItemOperation[] operations = NodeManagerOperations.CreateMonitoredItem(
                [items[0]], out ServiceResult[] errors);
            using var context = new OperationContext(items[0]);
            await host.TransferMonitoredItemsAsync(
                context, sendInitialValues: true, operations, new MonitoredItemTransferOptions()).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            await host.DeleteMonitoredItemsAsync(context, operations).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            items[0].Dispose();
        }

        /// <summary>
        /// The EURange can have changed since the item was stored, or its owner may not read it any
        /// more. An item whose filter does not fit stays unresolved.
        /// </summary>
        [Test]
        public async Task HostRestoresAPercentDeadbandWithTheCurrentEuRangeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            StoredMonitoredItem level = StoreFiltered(LevelPath, 1);
            StoredMonitoredItem speed = StoreFiltered(SpeedPath, 2);
            IMonitoredItem[] items = new IMonitoredItem[2];

            await host.RestoreMonitoredItemsAsync([level, speed], items, new UserIdentity()).ConfigureAwait(false);

            await ContinuedAsync(items[0]).ConfigureAwait(false);
            Assert.That(items[0].DataChangeItem!.ToStorableMonitoredItem().Range, Is.EqualTo(200));
            await ContinuedAsync(items[1], isServed: false).ConfigureAwait(false);
            items[1].Dispose();
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);

            try
            {
                foreach (uint id in new uint[] { 3, 4 })
                {
                    // what the property itself does not allow stays denied when nothing limits its user.
                    raw.Overlays["Tools.Level.EURange"] = id == 3 ? DenyAccess : DenyNode;
                    StoredMonitoredItem denied = StoreFiltered(LevelPath, id);
                    await host.RestoreMonitoredItemsAsync([denied], items, new UserIdentity()).ConfigureAwait(false);
                    await ContinuedAsync(items[0], isServed: false).ConfigureAwait(false);
                    items[0].Dispose();
                }
            }
            finally
            {
                raw.Overlays.Clear();
            }
            await SamplingStoppedAsync(raw).ConfigureAwait(false);

            StoredMonitoredItem StoreFiltered(string path, uint id)
            {
                StoredMonitoredItem stored = StoreItem(raw.Id(path), id);
                stored.OriginalFilter = Deadband(DeadbandType.Percent, 10);
                stored.FilterToUse = Deadband(DeadbandType.Percent, 10);
                stored.Range = 5;
                return stored;
            }
        }

        /// <summary>
        /// The host samples the Value of a variable no faster than the variable supports, when the
        /// provider tells it.
        /// </summary>
        [Test]
        public async Task HostSamplesNoFasterThanTheVariableSupportsAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id(SpeedPath);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(speed).ConfigureAwait(false);
                Assert.That(item.RevisedSamplingInterval, Is.LessThan(5000));

                raw.MinimumSamplingIntervals[SpeedPath] = 5000;
                MonitoredItemModifyResult modified = await client.ModifyItemAsync(item.MonitoredItemId, null)
                    .ConfigureAwait(false);
                Assert.That(modified.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(modified.RevisedSamplingInterval, Is.GreaterThanOrEqualTo(5000));
                MonitoredItemCreateResult slow = await client.MonitorAsync(speed).ConfigureAwait(false);
                Assert.That(slow.RevisedSamplingInterval, Is.GreaterThanOrEqualTo(5000));

                // the interval is that of the Value.
                MonitoredItemCreateResult name = await client.MonitorAsync(speed, null, Attributes.DisplayName)
                    .ConfigureAwait(false);
                Assert.That(name.RevisedSamplingInterval, Is.LessThan(5000));

                // neither tells how fast the host may sample.
                foreach (double interval in new[] { MinimumSamplingIntervals.Continuous, double.NaN })
                {
                    raw.MinimumSamplingIntervals[SpeedPath] = interval;
                    MonitoredItemCreateResult fast = await client.MonitorAsync(speed).ConfigureAwait(false);
                    Assert.That(fast.RevisedSamplingInterval, Is.EqualTo(item.RevisedSamplingInterval));
                    modified = await client.ModifyItemAsync(slow.MonitoredItemId, null).ConfigureAwait(false);
                    Assert.That(modified.RevisedSamplingInterval, Is.EqualTo(item.RevisedSamplingInterval));
                }
            }
            finally
            {
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// A provider does not have to tell the class of a node; its Value can be monitored too.
        /// </summary>
        [Test]
        public async Task HostSamplesANodeOfAnUnknownClassAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            raw.Overlays[SpeedPath] = metadata => metadata.NodeClass = NodeClass.Unspecified;
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// The items belong to the host, so they continue with the provider that replaces theirs.
        /// </summary>
        [Test]
        public async Task MonitoredItemsSurviveTheReplacementOfTheirProviderAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider first = null!;
            DictionaryNodeProvider second = null!;
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(NodeProviders.CreateFactory(
                        (_, _) => first = new DictionaryNodeProvider(ReloadNamespaceUri), ReloadNamespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            NodeManagerSlot slot = added.Registrations[0].Slot;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client
                .MonitorAsync(first.Id(SpeedPath), Deadband(DeadbandType.Absolute, 1)).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));

            LifecycleResult replaced = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Replace(slot, NodeProviders.CreateFactory(
                        (_, _) => second = new DictionaryNodeProvider(ReloadNamespaceUri) { InitialSpeed = 7.0 },
                        ReloadNamespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);

            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            second.SetValue(SpeedPath, Variant.From(9.0));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(9.0));
            await replaced.Retired.WaitAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(first.Stopped, Is.True);
            await SamplingStoppedAsync(first).ConfigureAwait(false);

            // the service still knows the item.
            Assert.That(
                await client.ModifyAsync(item.MonitoredItemId, null).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));

            await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Remove(slot)], timeout.Token).ConfigureAwait(false);
            DataValue removed = await client.NextAsync().ConfigureAwait(false);
            Assert.That(removed.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            await SamplingStoppedAsync(second).ConfigureAwait(false);
        }

        /// <summary>
        /// The references other node managers declared move to the replacement; without the node
        /// the other side goes too, also when the replacement resolves the id of the node.
        /// </summary>
        [Test]
        public async Task ReferencesOfOtherManagersSurviveTheReplacementOfTheProviderAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            IAddressSpaceDirectory directory = m_server.RawProvider.Context.AddressSpace;
            DictionaryNodeProvider first = null!;
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(NodeProviders.CreateFactory(
                        (_, _) => first = new DictionaryNodeProvider(ReloadNamespaceUri) { Extra = "Remote.Station" },
                        ReloadNamespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            NodeManagerSlot slot = added.Registrations[0].Slot;
            NodeId other = InMemoryId("Plant.Line");
            string[] sources = ["Plant.Line.Station", "Plant.Line.Secret", "Tools", "Remote.Station"];
            foreach (string source in sources)
            {
                await ReferBothWaysAsync(first.Id(source)).ConfigureAwait(false);
            }
            await directory.RemoveReferencesAsync(
                [
                    new LocalReference(first.Id("Tools"), ReferenceTypeIds.HasEventSource, false, other),
                    new LocalReference(other, ReferenceTypeIds.HasEventSource, true, first.Id("Tools"))
                ]).ConfigureAwait(false);
            Assert.That(await RefersToAsync(first.Id("Tools"), other).ConfigureAwait(false), Is.False);
            Assert.That(HasSource("Tools"), Is.False);
            Assert.That(HasSource("Plant.Line.Secret"), Is.True);
            Assert.That(HasSource("Remote.Station"), Is.True);

            LifecycleResult replaced = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Replace(slot, NodeProviders.CreateFactory(
                        (_, _) => new DictionaryNodeProvider(ReloadNamespaceUri) { Omitted = "Plant.Line.Secret" },
                        ReloadNamespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            // the references to a node that is gone are removed with the old provider.
            await replaced.Retired.WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(await RefersToAsync(first.Id("Plant.Line.Station"), other).ConfigureAwait(false), Is.True);
            Assert.That(await RefersToAsync(other, first.Id("Plant.Line.Station")).ConfigureAwait(false), Is.True);
            Assert.That(HasSource("Plant.Line.Station"), Is.True);
            Assert.That(HasSource("Plant.Line.Secret"), Is.False);
            Assert.That(HasSource("Remote.Station"), Is.False);
            Assert.That(await RefersToAsync(first.Id("Tools"), other).ConfigureAwait(false), Is.False);

            await RefusedAsync(CreateObservedFactory(new CountingObserver()), "raw provider").ConfigureAwait(false);
            await RefusedAsync(
                NodeProviders.CreateFactory(
                    (_, _) => new ReadOnlyNodeProvider(new DictionaryNodeProvider(ReloadNamespaceUri)),
                    ReloadNamespaceUri),
                nameof(IExternalReferenceTarget)).ConfigureAwait(false);
            // a replacement that cannot tell whether it has the node does not lose the references either.
            ServiceResultException? failed = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ReplaceAsync(NodeProviders.CreateFactory(
                    (_, _) =>
                    {
                        var unreachable = new DictionaryNodeProvider(ReloadNamespaceUri);
                        unreachable.Overlays["Plant.Line.Station"] =
                            _ => throw new ServiceResultException(StatusCodes.BadDeviceFailure);
                        return unreachable;
                    },
                    ReloadNamespaceUri)).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(failed!.StatusCode, Is.EqualTo(StatusCodes.BadDeviceFailure));
            Assert.That(await RefersToAsync(first.Id("Plant.Line.Station"), other).ConfigureAwait(false), Is.True);
            Assert.That(HasSource("Plant.Line.Station"), Is.True);

            // without a replacement the other side goes with the provider.
            LifecycleResult removed = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Remove(slot)], timeout.Token).ConfigureAwait(false);
            await removed.Retired.WaitAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(HasSource("Plant.Line.Station"), Is.False);

            async Task ReplaceAsync(IAsyncNodeManagerFactory factory)
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Replace(slot, factory)], timeout.Token).ConfigureAwait(false);
            }

            async Task RefusedAsync(IAsyncNodeManagerFactory factory, string reason)
            {
                NotSupportedException? refused = await Assert.ThrowsAsync<NotSupportedException>(
                    async () => await ReplaceAsync(factory).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(refused!.Message, Does.Contain(reason));
            }

            async Task ReferBothWaysAsync(NodeId source)
            {
                await directory.AddReferencesAsync(
                    source,
                    [
                        new ReferenceNode
                        {
                            ReferenceTypeId = ReferenceTypeIds.HasEventSource,
                            IsInverse = false,
                            TargetId = other
                        }
                    ]).ConfigureAwait(false);
                await directory.AddReferencesAsync(
                    other,
                    [
                        new ReferenceNode
                        {
                            ReferenceTypeId = ReferenceTypeIds.HasEventSource,
                            IsInverse = true,
                            TargetId = source
                        }
                    ]).ConfigureAwait(false);
            }

            // Browse hides a reference to a node that is gone, so look at the node itself.
            bool HasSource(string path)
            {
                return m_server.InMemory.Find(other)!
                    .ReferenceExists(ReferenceTypeIds.HasEventSource, true, first.Id(path));
            }

            async Task<bool> RefersToAsync(NodeId source, NodeId target)
            {
                ArrayOf<ReferenceDescription> references = await BrowseAsync(source, BrowseDirection.Both)
                    .ConfigureAwait(false);
                return references.ToList().Any(
                    reference => reference.ReferenceTypeId == ReferenceTypeIds.HasEventSource &&
                        reference.NodeId == target);
            }
        }

        [Test]
        public async Task ObserverSeesItemsThatMoveToAnotherManagerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var first = new CountingObserver();
            var second = new CountingObserver();
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(CreateObservedFactory(first))], timeout.Token).ConfigureAwait(false);
            NodeManagerSlot slot = added.Registrations[0].Slot;
            NodeId variable = NodeId.Create(
                "Variable", ReloadNamespaceUri, m_server.CurrentInstance.NamespaceUris);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(variable).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));

            await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Replace(slot, CreateObservedFactory(second))], timeout.Token)
                .ConfigureAwait(false);

            Assert.That((first.Created, first.Attached, first.Detached), Is.EqualTo((1, 0, 1)));
            Assert.That((second.Created, second.Attached, second.Detached), Is.EqualTo((0, 1, 0)));
            await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Remove(slot)], timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The observers are told once the items belong to the new session.
        /// </summary>
        [Test]
        public async Task ObserverSeesTheNewSessionOfTransferredItemsAsync()
        {
            const string applicationUri = "urn:localhost:opcfoundation.org:ProviderTierTests";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var observer = new SessionObserver();
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(CreateObservedFactory([observer]))], timeout.Token)
                .ConfigureAwait(false);
            NodeId variable = NodeId.Create("Variable", ReloadNamespaceUri, m_server.CurrentInstance.NamespaceUris);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, applicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, applicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(variable).ConfigureAwait(false);
            NodeId before = SessionOf(source);

            await destination.TransferAsync(source).ConfigureAwait(false);

            NodeId after = SessionOf(source);
            Assert.That(after, Is.Not.EqualTo(before));
            Assert.That(observer.Sessions, Is.EqualTo(new[] { after }));
            await RemoveStepsAsync(added.Registrations[0].Slot, timeout.Token).ConfigureAwait(false);

            NodeId SessionOf(Subscriber subscriber)
            {
                return m_server.CurrentInstance.SubscriptionManager.GetSubscriptions()
                    .Single(subscription => subscription.Id == subscriber.SubscriptionId).Session.Id;
            }
        }

        private sealed class SessionObserver : NodeManagerObserver
        {
            /// <summary>The sessions the transferred items belong to.</summary>
            public ConcurrentQueue<NodeId> Sessions { get; } = new();

            /// <summary>The items that were created.</summary>
            public ConcurrentQueue<IMonitoredItem> Items { get; } = new();

            public override void OnMonitoredItemCreated(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem)
            {
                Items.Enqueue(monitoredItem);
            }

            public override ValueTask OnMonitoredItemsTransferredAsync(
                ServerSystemContext context,
                ArrayOf<IMonitoredItem> monitoredItems,
                CancellationToken cancellationToken)
            {
                foreach (IMonitoredItem item in monitoredItems)
                {
                    Sessions.Enqueue(item.Session.Id);
                }
                return default;
            }
        }

        /// <summary>
        /// An item has left the old manager when its observers are told, so one that fails changes
        /// nothing. The observers of the new manager can refuse the item, which then ends.
        /// </summary>
        [Test]
        public async Task ObserversThatFailWhileAnItemMovesAsync([Values] bool refused)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var first = new CountingObserver();
            var second = new CountingObserver();
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync(
                    [LifecycleChange.Add(CreateObservedFactory([new RefusingObserver(false, true), first]))],
                    timeout.Token)
                .ConfigureAwait(false);
            NodeManagerSlot slot = added.Registrations[0].Slot;
            NodeId variable = NodeId.Create(
                "Variable", ReloadNamespaceUri, m_server.CurrentInstance.NamespaceUris);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                await client.MonitorAsync(variable).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(1.0));

                await m_server.NodeManagerLifecycle
                    .ApplyAsync(
                        [
                            LifecycleChange.Replace(
                                slot, CreateObservedFactory([second, new RefusingObserver(refused, false)]))
                        ],
                        timeout.Token)
                    .ConfigureAwait(false);

                Assert.That(first.Detached, Is.EqualTo(1));
                // the server can offer an item that was refused once more.
                Assert.That(second.Attached, refused ? Is.Positive : Is.EqualTo(1));
                Assert.That(second.Detached, Is.EqualTo(refused ? second.Attached : 0));
                if (refused)
                {
                    // the first value of the replacement is queued before its observers are asked.
                    DataValue last;
                    do
                    {
                        last = await client.NextAsync().ConfigureAwait(false);
                    }
                    while (!StatusCode.IsBad(last.StatusCode));
                }
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(slot)], timeout.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Fails when an item arrives or leaves.
        /// </summary>
        private sealed class RefusingObserver(bool refusesItems, bool failsForDetachedItems) : NodeManagerObserver
        {
            public override ValueTask OnMonitoredItemAttachedAsync(
                ServerSystemContext context,
                NodeHandle handle,
                IMonitoredItem monitoredItem,
                CancellationToken cancellationToken)
            {
                return refusesItems ? throw new InvalidOperationException("The observer refuses the item.") : default;
            }

            public override ValueTask OnMonitoredItemDetachedAsync(
                ServerSystemContext context,
                NodeHandle handle,
                IMonitoredItem monitoredItem,
                CancellationToken cancellationToken)
            {
                return failsForDetachedItems
                    ? throw new InvalidOperationException("The observer cannot release the item.")
                    : default;
            }
        }

        /// <summary>
        /// The validator of the in-memory manager refuses the trigger on the timestamp.
        /// </summary>
        [Test]
        public async Task ValidatorOfTheDefinitionRefusesFiltersAsync()
        {
            NodeId speed = InMemoryId(SpeedPath);
            var refused = new DataChangeFilter { Trigger = DataChangeTrigger.StatusValueTimestamp };
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);

            MonitoredItemCreateResult created = await client.MonitorAsync(speed, refused).ConfigureAwait(false);
            Assert.That(created.StatusCode, Is.EqualTo(StatusCodes.BadFilterNotAllowed));

            MonitoredItemCreateResult item = await client
                .MonitorAsync(speed, Deadband(DeadbandType.Absolute, 1)).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(
                await client.ModifyAsync(item.MonitoredItemId, refused).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadFilterNotAllowed));
            Assert.That(
                await client.ModifyAsync(item.MonitoredItemId, null).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// The validator of the replacement decides about the filter of an item it takes over. Its
        /// refusal ends that item, whatever the status, and neither the others nor the replacement.
        /// </summary>
        [Test]
        public async Task FilterTheReplacementRefusesEndsItsItemOnlyAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var second = new CountingObserver();
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Add(CreateObservedFactory(new CountingObserver()))], timeout.Token)
                .ConfigureAwait(false);
            NodeManagerSlot slot = added.Registrations[0].Slot;
            NodeId variable = NodeId.Create(
                "Variable", ReloadNamespaceUri, m_server.CurrentInstance.NamespaceUris);
            await using Subscriber filtered = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await using Subscriber plain = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await filtered.MonitorAsync(variable, Deadband(DeadbandType.Absolute, 1)).ConfigureAwait(false);
            await plain.MonitorAsync(variable).ConfigureAwait(false);
            Assert.That(await filtered.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(1.0));

            await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Replace(
                        slot, CreateObservedFactory(second, StatusCodes.BadMonitoredItemFilterUnsupported))
                ],
                timeout.Token).ConfigureAwait(false);

            Assert.That(second.Attached, Is.EqualTo(1));
            DataValue ended = await filtered.NextAsync().ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(ended.StatusCode), Is.True);
            await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Remove(slot)], timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// A client can remove the filter of an item while the validator of the replacement decides about it:
        /// before the replacement is published, and when it takes the item over. The item goes on.
        /// </summary>
        [Test]
        public async Task FilterRemovedWhileTheValidatorDecidesEndsNoItemAsync([Values(1, 2)] int check)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var second = new CountingObserver();
            NodeManagerSlot slot = await AddObservedAsync([new CountingObserver()], timeout.Token)
                .ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client
                .MonitorAsync(ReloadVariable(), Deadband(DeadbandType.Absolute, 1)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(1.0));
            int checks = 0;
            StatusCode? modified = null;

            await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Replace(slot, new ReloadableManagerFactory([second], ValidateAsync, 2.0))],
                timeout.Token).ConfigureAwait(false);

            Assert.That(modified, Is.EqualTo(StatusCodes.Good));
            Assert.That(checks, Is.EqualTo(check));
            Assert.That(second.Attached, Is.EqualTo(1));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(2.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            async ValueTask<StatusCode> ValidateAsync()
            {
                if (Interlocked.Increment(ref checks) < check)
                {
                    return StatusCodes.Good;
                }
                modified = await client.ModifyAsync(item.MonitoredItemId, null)
                    .WaitAsync(timeout.Token).ConfigureAwait(false);
                return StatusCodes.BadMonitoredItemFilterUnsupported;
            }
        }

        private static ReloadableManagerFactory CreateObservedFactory(
            CountingObserver observer,
            StatusCode filterStatus = default)
        {
            return new ReloadableManagerFactory([observer], () => new ValueTask<StatusCode>(filterStatus));
        }

        private static ReloadableManagerFactory CreateObservedFactory(NodeManagerObserver[] observers)
        {
            return new ReloadableManagerFactory(observers, () => new ValueTask<StatusCode>(StatusCodes.Good));
        }

        private static StoredMonitoredItem StoreItem(NodeId nodeId, uint id)
        {
            return new StoredMonitoredItem
            {
                // the server that has stored it does not give the id to a new item; this one starts with 1.
                Id = 1_000_000 + id,
                SubscriptionId = 1,
                NodeId = nodeId,
                AttributeId = Attributes.Value,
                IndexRange = string.Empty,
                TypeMask = MonitoredItemTypeMask.DataChange,
                MonitoringMode = MonitoringMode.Reporting,
                TimestampsToReturn = TimestampsToReturn.Both,
                SamplingInterval = 100,
                SourceSamplingInterval = 1,
                QueueSize = 10
            };
        }

        private static DataChangeFilter Deadband(DeadbandType type, double value)
        {
            return new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)type,
                DeadbandValue = value
            };
        }

        private IAsyncNodeManager HostOf(string namespaceUri)
        {
            return ((MasterNodeManager)m_server.CurrentInstance.NodeManager).AsyncNodeManagers
                .First(manager => manager.NamespaceUris.Contains(namespaceUri));
        }

        private async Task<DataValue> ReadAttributeAsync(NodeId nodeId, uint attributeId)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            ReadResponse response = await m_server.ReadAsync(
                m_secureChannelContext,
                m_requestHeader,
                0,
                TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = nodeId, AttributeId = attributeId }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        /// <summary>
        /// Waits until the provider was read twice: the second read started after the call.
        /// </summary>
        private static async Task SampledAsync(DictionaryNodeProvider provider)
        {
            provider.ForgetReceived();
            var elapsed = Stopwatch.StartNew();
            while (provider.Received.Count < 2)
            {
                Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The provider is not sampled.");
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Waits until the provider was not read for longer than the sampling interval.
        /// </summary>
        private static async Task SamplingStoppedAsync(DictionaryNodeProvider provider)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The provider is still sampled.");
                provider.ForgetReceived();
                await Task.Delay(500).ConfigureAwait(false);
            }
            while (!provider.Received.IsEmpty);
        }

        /// <summary>
        /// A session with one subscription.
        /// </summary>
        private sealed class Subscriber : IAsyncDisposable
        {
            private Subscriber(
                ProviderTierTestServer server,
                RequestHeader header,
                SecureChannelContext channel,
                uint subscriptionId)
            {
                m_server = server;
                m_header = header;
                m_channel = channel;
                m_subscriptionId = subscriptionId;
            }

            public uint SubscriptionId => m_subscriptionId;

            /// <summary>
            /// Creates the session, on a secure channel when the application is named: only then can it
            /// take over the subscription of another anonymous session.
            /// </summary>
            public static async Task<Subscriber> CreateAsync(
                ProviderTierTestServer server,
                string? applicationUri = null)
            {
                (RequestHeader header, SecureChannelContext channel) = await server
                    .CreateAndActivateSessionAsync(
                        nameof(Subscriber),
                        useSecurity: applicationUri != null,
                        clientApplicationUri: applicationUri).ConfigureAwait(false);
                header.Timestamp = DateTimeUtc.Now;
                CreateSubscriptionResponse response = await server.CreateSubscriptionAsync(
                    channel, header, 50, 600, 10, 0, true, 0, RequestLifetime.None).ConfigureAwait(false);
                return new Subscriber(server, header, channel, response.SubscriptionId);
            }

            public async Task<MonitoredItemCreateResult> MonitorAsync(
                NodeId nodeId,
                MonitoringFilter? filter = null,
                uint attributeId = Attributes.Value,
                uint queueSize = 10)
            {
                return (await MonitorAsync(nodeId, [attributeId], filter, queueSize).ConfigureAwait(false))[0];
            }

            /// <summary>
            /// Monitors several attributes of a node with one request.
            /// </summary>
            public Task<ArrayOf<MonitoredItemCreateResult>> MonitorAsync(
                NodeId nodeId,
                uint[] attributeIds,
                MonitoringFilter? filter = null,
                uint queueSize = 10)
            {
                return MonitorAsync(
                    Array.ConvertAll(
                        attributeIds, attributeId => new ReadValueId { NodeId = nodeId, AttributeId = attributeId }),
                    filter,
                    queueSize);
            }

            /// <summary>
            /// Monitors the values of several nodes with one request.
            /// </summary>
            public Task<ArrayOf<MonitoredItemCreateResult>> MonitorNodesAsync(params NodeId[] nodeIds)
            {
                return MonitorAsync(
                    Array.ConvertAll(
                        nodeIds, nodeId => new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }),
                    filter: null,
                    queueSize: 10);
            }

            private async Task<ArrayOf<MonitoredItemCreateResult>> MonitorAsync(
                ReadValueId[] itemsToMonitor,
                MonitoringFilter? filter,
                uint queueSize)
            {
                CreateMonitoredItemsResponse response = await m_server.CreateMonitoredItemsAsync(
                    m_channel,
                    Header(),
                    m_subscriptionId,
                    TimestampsToReturn.Both,
                    Array.ConvertAll(itemsToMonitor, itemToMonitor => new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = itemToMonitor,
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = Parameters(filter, queueSize: queueSize)
                    }).ToArrayOf(),
                    RequestLifetime.None).ConfigureAwait(false);
                return response.Results;
            }

            /// <summary>
            /// The next status that the server reports for a subscription of the session. The other
            /// answers of the server do not extend the time the status has.
            /// </summary>
            public async Task<StatusCode> NextStatusAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (true)
                {
                    PublishResponse response = await m_server
                        .PublishAsync(m_channel, Header(), [], RequestLifetime.None).AsTask()
                        .WaitAsync(timeout.Token).ConfigureAwait(false);
                    foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                    {
                        if (data.TryGetValue(out StatusChangeNotification? change))
                        {
                            return change!.Status;
                        }
                    }
                }
            }

            /// <summary>
            /// Takes over the subscription of another session.
            /// </summary>
            public async Task TransferAsync(Subscriber source)
            {
                TransferSubscriptionsResponse response = await m_server.TransferSubscriptionsAsync(
                    m_channel, Header(), [source.m_subscriptionId], false, RequestLifetime.None)
                    .ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            }

            public async Task<StatusCode> ModifyAsync(uint itemId, MonitoringFilter? filter)
            {
                return (await ModifyItemAsync(itemId, filter).ConfigureAwait(false)).StatusCode;
            }

            public async Task<MonitoredItemModifyResult> ModifyItemAsync(
                uint itemId, MonitoringFilter? filter, double samplingInterval = 50, uint queueSize = 10)
            {
                ModifyMonitoredItemsResponse response = await m_server.ModifyMonitoredItemsAsync(
                    m_channel,
                    Header(),
                    m_subscriptionId,
                    TimestampsToReturn.Both,
                    [
                        new MonitoredItemModifyRequest
                        {
                            MonitoredItemId = itemId,
                            RequestedParameters = Parameters(filter, samplingInterval, queueSize)
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                return response.Results[0];
            }

            public async Task SetModeAsync(uint itemId, MonitoringMode mode)
            {
                SetMonitoringModeResponse response = await m_server.SetMonitoringModeAsync(
                    m_channel, Header(), m_subscriptionId, mode, [itemId], RequestLifetime.None).ConfigureAwait(false);
                Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
            }

            public async Task DeleteAsync(uint itemId)
            {
                DeleteMonitoredItemsResponse response = await m_server.DeleteMonitoredItemsAsync(
                    m_channel, Header(), m_subscriptionId, [itemId], RequestLifetime.None).ConfigureAwait(false);
                Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
            }

            /// <summary>
            /// The next value of type <typeparamref name="T"/> that a monitored item reports.
            /// </summary>
            public async Task<T> NextAsync<T>()
            {
                DataValue value = await NextAsync().ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(value.WrappedValue.AsBoxedObject(), Is.InstanceOf<T>());
                return (T)value.WrappedValue.AsBoxedObject()!;
            }

            /// <summary>
            /// The next value that a monitored item reports.
            /// </summary>
            public async Task<DataValue> NextAsync()
            {
                var elapsed = Stopwatch.StartNew();
                while (m_values.Count == 0)
                {
                    Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "No value was reported.");
                    PublishResponse response = await m_server.PublishAsync(
                        m_channel, Header(), m_acknowledgements, RequestLifetime.None).ConfigureAwait(false);
                    m_acknowledgements = [];
                    foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                    {
                        if (data.TryGetValue(out DataChangeNotification? changes))
                        {
                            foreach (MonitoredItemNotification change in changes!.MonitoredItems)
                            {
                                m_values.Enqueue(change.Value);
                            }
                            m_acknowledgements =
                            [
                                new SubscriptionAcknowledgement
                                {
                                    SubscriptionId = response.SubscriptionId,
                                    SequenceNumber = response.NotificationMessage.SequenceNumber
                                }
                            ];
                        }
                    }
                }
                return m_values.Dequeue();
            }

            public async ValueTask DisposeAsync()
            {
                await m_server.CloseSessionAsync(m_channel, Header(), true, RequestLifetime.None).ConfigureAwait(false);
            }

            private static MonitoringParameters Parameters(
                MonitoringFilter? filter, double samplingInterval = 50, uint queueSize = 10)
            {
                return new MonitoringParameters
                {
                    SamplingInterval = samplingInterval,
                    QueueSize = queueSize,
                    DiscardOldest = true,
                    Filter = filter == null ? default : new ExtensionObject(filter)
                };
            }

            private RequestHeader Header()
            {
                m_header.Timestamp = DateTimeUtc.Now;
                return m_header;
            }

            private readonly ProviderTierTestServer m_server;
            private readonly RequestHeader m_header;
            private readonly SecureChannelContext m_channel;
            private readonly uint m_subscriptionId;
            private readonly Queue<DataValue> m_values = new();
            private ArrayOf<SubscriptionAcknowledgement> m_acknowledgements = [];
        }

        private sealed class ReloadableManagerFactory(
            NodeManagerObserver[] observers,
            Func<ValueTask<StatusCode>> validateFilter,
            double initialValue = 1.0)
            : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [ReloadNamespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext context,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(
                    new ReloadableManager(context, configuration, observers, validateFilter, initialValue));
            }
        }

        private static BaseDataVariableState CreateVariable(ISystemContext context, string namespaceUri, double value)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = NodeId.Create("Variable", namespaceUri, context.NamespaceUris),
                BrowseName = QualifiedName.From("Variable"),
                DisplayName = LocalizedText.From("Variable"),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = Variant.From(value)
            };
        }

        /// <summary>
        /// A fluent node manager with one variable that can be replaced at runtime.
        /// </summary>
        private sealed class ReloadableManager : FluentNodeManagerBase, INodeManagerReloadParticipant
        {
            public ReloadableManager(
                INodeProviderContext context,
                ApplicationConfiguration configuration,
                NodeManagerObserver[] observers,
                Func<ValueTask<StatusCode>> validateFilter,
                double initialValue)
                : base(context, configuration, ReloadNamespaceUri)
            {
                m_observers = observers;
                m_validateFilter = validateFilter;
                m_initialValue = initialValue;
            }

            public ValueTask<ArrayOf<LocalReference>> PrepareReloadAsync(
                IAsyncNodeManager replacement,
                CancellationToken ct = default)
            {
                return new ValueTask<ArrayOf<LocalReference>>([]);
            }

            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition
                    .AddNodes(context => [CreateVariable(context, ReloadNamespaceUri, m_initialValue)])
                    .ValidateMonitoringFilter((_, _, _, filter, _) => filter.IsNull
                        ? new ValueTask<StatusCode>(StatusCodes.Good)
                        : m_validateFilter());
                foreach (NodeManagerObserver observer in m_observers)
                {
                    definition.Observe(observer);
                }
            }

            private readonly NodeManagerObserver[] m_observers;
            private readonly Func<ValueTask<StatusCode>> m_validateFilter;
            private readonly double m_initialValue;
        }
    }
}
