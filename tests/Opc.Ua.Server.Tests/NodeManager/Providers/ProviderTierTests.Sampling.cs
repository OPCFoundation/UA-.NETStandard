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
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// What the host of a raw provider makes of the answers of the provider: access that changes
    /// during a read, attributes of the user, the EURange, and the interval of an item that another
    /// source served before.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        private const string LevelRangePath = "Tools.Level.EURange";

        /// <summary>
        /// The provider can make a variable unreadable while it reads a sample, for everybody or for
        /// the user only. The subscriber gets the denial instead of the value: from the periodic
        /// samples, and from the one that is taken at once when an item is enabled. A node that the
        /// provider keeps in its handle does not change that, whatever access it shows.
        /// </summary>
        [Test]
        public async Task ReadAccessRevokedDuringASampleHidesTheValueAsync(
            [Values] bool forUser,
            [Values] bool enabled,
            [Values] bool hasNode)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            raw.HandleNode = hasNode ? CreateReadableNode(raw) : null;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            if (enabled)
            {
                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Disabled).ConfigureAwait(false);
                await SamplingStoppedAsync(raw).ConfigureAwait(false);
            }
            try
            {
                raw.BeforeRead = () =>
                {
                    (forUser ? raw.UserOverlays : raw.Overlays)[SpeedPath] = Revoke(unreadable: true);
                    raw.SetValue(SpeedPath, Variant.From(100.0));
                    return default;
                };
                if (enabled)
                {
                    await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);
                }

                DataValue denied = await client.NextAsync().ConfigureAwait(false);

                Assert.That(
                    denied.StatusCode,
                    Is.EqualTo(forUser ? StatusCodes.BadUserAccessDenied : StatusCodes.BadNotReadable));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                raw.BeforeRead = null;
                raw.HandleNode = null;
                raw.ClearOverlays();
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// A provider can put a node into its handles for itself. The host asks the provider for the
        /// access and for the values nevertheless, also when an item is enabled again.
        /// </summary>
        [Test]
        public async Task NodeInTheHandleDoesNotAnswerForTheProviderAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            raw.HandleNode = CreateReadableNode(raw);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));

                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Disabled).ConfigureAwait(false);
                raw.SetValue(SpeedPath, Variant.From(43.0));
                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(43.0));

                raw.Overlays[SpeedPath] = DenyAccess;
                raw.SetValue(SpeedPath, Variant.From(44.0));
                DataValue denied = await client.NextAsync().ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                raw.HandleNode = null;
                raw.ClearOverlays();
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// A node for the handle of the variable, which everybody may read and which has another value.
        /// </summary>
        private static BaseDataVariableState CreateReadableNode(DictionaryNodeProvider raw)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = raw.Id(SpeedPath),
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = Variant.From(-1.0)
            };
        }

        /// <summary>
        /// The provider does not read a value for a subscriber that may not see it: from the periodic
        /// samples, and from the one that is taken at once when an item is enabled.
        /// </summary>
        [Test]
        public async Task ValueIsNotReadWithoutAccessAsync([Values] bool enabled)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            try
            {
                if (enabled)
                {
                    await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Disabled).ConfigureAwait(false);
                    await SamplingStoppedAsync(raw).ConfigureAwait(false);
                }
                raw.Overlays[SpeedPath] = DenyAccess;
                if (enabled)
                {
                    await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);
                }

                DataValue denied = await client.NextAsync().ConfigureAwait(false);

                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                if (!enabled)
                {
                    raw.ForgetReceived();
                }
                await Task.Delay(300).ConfigureAwait(false);
                Assert.That(raw.Received, Has.No.Member("Read " + SpeedPath));

                raw.ClearOverlays();
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            }
            finally
            {
                raw.ClearOverlays();
            }
        }

        /// <summary>
        /// The provider can hide a value while the host reads the interval of the variable. It is not
        /// read for the subscriber any more, while the other items of the request get their values.
        /// </summary>
        [Test]
        public async Task ValueHiddenBeforeTheFirstReadIsNotReadAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            raw.BeforeRead = () =>
            {
                // the value is hidden, but the node and its name are not.
                raw.Overlays[SpeedPath] = AllowWriteAttribute;
                return default;
            };
            try
            {
                ArrayOf<MonitoredItemCreateResult> items = await client
                    .MonitorAsync(raw.Id(SpeedPath), [Attributes.Value, Attributes.DisplayName])
                    .ConfigureAwait(false);
                Assert.That(items.ToList().ConvertAll(item => item.StatusCode), Is.All.EqualTo(StatusCodes.Good));

                DataValue[] values =
                [
                    await client.NextAsync().ConfigureAwait(false),
                    await client.NextAsync().ConfigureAwait(false)
                ];

                DataValue denied = values.Single(value => value.StatusCode == StatusCodes.BadUserAccessDenied);
                Assert.That(denied.WrappedValue.IsNull, Is.True);
                Assert.That(
                    values.Single(value => value.StatusCode == StatusCodes.Good).WrappedValue,
                    Is.EqualTo(Variant.From(new LocalizedText("Speed"))));
                await Task.Delay(300).ConfigureAwait(false);
                Assert.That(raw.Received, Has.Member("Read the interval of " + SpeedPath));
                Assert.That(raw.Received, Has.No.Member("Read " + SpeedPath));
            }
            finally
            {
                raw.BeforeRead = null;
                raw.ClearOverlays();
            }
        }

        /// <summary>
        /// The minimum interval says what the variable supports. The server reads it for itself, so it
        /// applies to a subscriber that may only read the value.
        /// </summary>
        [Test]
        public async Task MinimumIntervalAppliesWithoutAccessToItAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            raw.MinimumSamplingIntervals[SpeedPath] = 5000;
            raw.Overlays[SpeedPath] = metadata => metadata.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)PermissionType.Read
                }
            ];
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                MonitoredItemModifyResult modified = await client.ModifyItemAsync(item.MonitoredItemId, null)
                    .ConfigureAwait(false);

                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(item.RevisedSamplingInterval, Is.GreaterThanOrEqualTo(5000));
                Assert.That(modified.RevisedSamplingInterval, Is.GreaterThanOrEqualTo(5000));
                Assert.That(raw.IsIntervalReadForUser, Is.False);
            }
            finally
            {
                raw.MinimumSamplingIntervals.Clear();
                raw.ClearOverlays();
            }
        }

        /// <summary>
        /// The stop of the provider can cut off a request that has some of its items already. None of
        /// them is sampled, so the request does not answer that they were created.
        /// </summary>
        [Test]
        public async Task RequestCutOffByTheStopCreatesNoItemAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ReloadNamespaceUri);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            int reads = 0;
            Task stop = Task.CompletedTask;
            provider.BeforeRead = async () =>
            {
                // after the interval and both values: the access level is read again for the user, when
                // the item of the value is complete.
                if (Interlocked.Increment(ref reads) == 3)
                {
                    stop = host.DeleteAddressSpaceAsync(timeout.Token).AsTask();
                    var cut = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (provider.LastReadToken.Register(() => cut.SetResult(true)))
                    {
                        await cut.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    }
                }
            };

            ArrayOf<MonitoredItemCreateResult> items = await client
                .MonitorAsync(provider.Id(SpeedPath), [Attributes.Value, Attributes.UserAccessLevel])
                .ConfigureAwait(false);

            await stop.ConfigureAwait(false);
            Assert.That(reads, Is.EqualTo(3));
            Assert.That(
                items.ToList().ConvertAll(item => item.StatusCode),
                Is.EqualTo(new StatusCode[] { StatusCodes.BadNodeIdUnknown, StatusCodes.BadNodeIdUnknown }));
            Assert.That(SubscriptionOf(client)!.MonitoredItemCount, Is.Zero);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// An item is not sampled before its first value is queued, also when another request starts
        /// the sampling of its own items meanwhile.
        /// </summary>
        [Test]
        public async Task ItemIsNotSampledBeforeItsFirstValueAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await using Subscriber other = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            raw.BeforeRead = async () =>
            {
                // the first read is the one of the interval.
                if (Interlocked.Increment(ref reads) == 2)
                {
                    entered.SetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
            };
            Task<MonitoredItemCreateResult> creation = client.MonitorAsync(raw.Id(SpeedPath));
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await other.MonitorAsync(raw.Id(LevelPath)).ConfigureAwait(false);
                await SampledAsync(raw).ConfigureAwait(false);
                await Task.Delay(200).ConfigureAwait(false);

                Assert.That(raw.Received, Has.No.Member("Read " + SpeedPath));
            }
            finally
            {
                raw.BeforeRead = null;
                release.SetResult(true);
            }
            Assert.That((await creation.ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            raw.SetValue(SpeedPath, Variant.From(43.0));
            try
            {
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(43.0));
            }
            finally
            {
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// The provider can answer the first read of an attribute it does not have with the status of
        /// the value. The item is refused like with an error.
        /// </summary>
        [Test]
        public async Task AttributeRefusedWithTheStatusOfTheValueIsNotMonitoredAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri);
                    provider.OwnAttributes[Attributes.Description] = Variant.From(LocalizedText.From("Fast"));
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client
                .MonitorAsync(provider.Id(SpeedPath), attributeId: Attributes.Description).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That((await client.NextAsync().ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri);
                    provider.AttributeStatuses[Attributes.Description] = StatusCodes.BadAttributeIdInvalid;
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            // the item of the old provider ends, and the new one gets none.
            Assert.That(StatusCode.IsBad((await client.NextAsync().ConfigureAwait(false)).StatusCode), Is.True);
            await SamplingStoppedAsync(provider).ConfigureAwait(false);
            item = await client
                .MonitorAsync(provider.Id(SpeedPath), attributeId: Attributes.Description).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.BadAttributeIdInvalid));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The first value of an attribute that depends on the user is read once more for the
        /// subscriber. The provider can hide the node during that read too.
        /// </summary>
        [Test]
        public async Task AccessRevokedDuringTheLastReadHidesAnAttributeOfTheUserAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            int reads = 0;
            raw.BeforeRead = () =>
            {
                if (Interlocked.Increment(ref reads) == 2)
                {
                    raw.Overlays[SpeedPath] = DenyAccess;
                }
                return default;
            };
            try
            {
                MonitoredItemCreateResult item = await client
                    .MonitorAsync(raw.Id(SpeedPath), attributeId: Attributes.UserAccessLevel).ConfigureAwait(false);
                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));

                DataValue denied = await client.NextAsync().ConfigureAwait(false);

                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                raw.BeforeRead = null;
                raw.ClearOverlays();
            }
        }

        /// <summary>
        /// What the provider itself says about the user does not exceed what the node allows, because
        /// the host refuses the rest. Below that the provider decides.
        /// </summary>
        [Test]
        public async Task AttributesOfTheUserDoNotExceedTheNodeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id(SpeedPath);
            NodeId echo = raw.Id("Tools.Echo");
            const AttributeWriteMask names = AttributeWriteMask.DisplayName | AttributeWriteMask.Description;
            try
            {
                Answer(AccessLevels.CurrentReadOrWrite, names, true);
                Allow(AccessLevels.CurrentRead, AttributeWriteMask.DisplayName, false);
                await ExpectAsync(AccessLevels.CurrentRead, AttributeWriteMask.DisplayName, false)
                    .ConfigureAwait(false);

                Answer(AccessLevels.CurrentRead, AttributeWriteMask.Description, false);
                Allow(AccessLevels.CurrentReadOrWrite, names, true);
                await ExpectAsync(AccessLevels.CurrentRead, AttributeWriteMask.Description, false)
                    .ConfigureAwait(false);

                Answer(AccessLevels.CurrentReadOrWrite, names, true);
                await ExpectAsync(AccessLevels.CurrentReadOrWrite, names, true).ConfigureAwait(false);
            }
            finally
            {
                raw.OwnAttributes.Clear();
                raw.ClearOverlays();
            }

            void Answer(byte access, AttributeWriteMask mask, bool executable)
            {
                raw.OwnAttributes[Attributes.UserAccessLevel] = Variant.From(access);
                raw.OwnAttributes[Attributes.UserWriteMask] = Variant.From((uint)mask);
                raw.OwnAttributes[Attributes.UserExecutable] = Variant.From(executable);
            }

            void Allow(byte access, AttributeWriteMask mask, bool executable)
            {
                raw.Overlays[SpeedPath] = metadata =>
                {
                    metadata.AccessLevel = access;
                    metadata.WriteMask = mask;
                    AllowWriteAttribute(metadata);
                };
                raw.Overlays["Tools.Echo"] = metadata => metadata.Executable = executable;
            }

            async Task ExpectAsync(byte access, AttributeWriteMask mask, bool executable)
            {
                Assert.That(
                    (await ReadAttributeAsync(speed, Attributes.UserAccessLevel).ConfigureAwait(false)).WrappedValue,
                    Is.EqualTo(Variant.From(access)));
                Assert.That(
                    (await ReadAttributeAsync(speed, Attributes.UserWriteMask).ConfigureAwait(false)).WrappedValue,
                    Is.EqualTo(Variant.From((uint)mask)));
                Assert.That(
                    (await ReadAttributeAsync(echo, Attributes.UserExecutable).ConfigureAwait(false)).WrappedValue,
                    Is.EqualTo(Variant.From(executable)));
            }
        }

        /// <summary>
        /// A user has no permission that the node, or else its namespace, does not grant, whether the
        /// provider describes the permissions of the user or answers the attribute itself. The host
        /// also applies the permissions the provider describes for the user, and their defaults.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, true)]
        public async Task UserRolePermissionsAreLimitedToWhatTheHostGrantsAsync(
            bool isAnswered,
            bool ofNamespace,
            bool ofUser)
        {
            const PermissionType granted =
                PermissionType.Browse | PermissionType.Read | PermissionType.ReadRolePermissions;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            ArrayOf<RolePermissionType> claimed =
            [
                Allow(ObjectIds.WellKnownRole_Anonymous, granted | PermissionType.Write),
                Allow(ObjectIds.WellKnownRole_Operator, PermissionType.Call)
            ];
            ArrayOf<RolePermissionType> nodeRoles = [Allow(ObjectIds.WellKnownRole_Anonymous, granted)];
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri);
                    provider.Overlays[SpeedPath] = metadata =>
                        metadata.RolePermissions = ofNamespace || ofUser ? [] : nodeRoles;
                    provider.UserOverlays[SpeedPath] = metadata =>
                        metadata.UserRolePermissions = !isAnswered ? claimed : ofUser && !ofNamespace ? nodeRoles : [];
                    if (isAnswered)
                    {
                        provider.OwnAttributes[Attributes.UserRolePermissions] = Variant.FromStructure(claimed);
                    }
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);
            NamespaceMetadataState? defaults = ofNamespace
                ? await m_server.CurrentInstance.NamespaceMetadata!
                    .CreateNamespaceMetadataStateAsync(ReloadNamespaceUri, timeout.Token).ConfigureAwait(false)
                : null;
            SetDefaults(nodeRoles);
            try
            {
                DataValue result = await ReadAttributeAsync(provider.Id(SpeedPath), Attributes.UserRolePermissions)
                    .ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.WrappedValue, Is.EqualTo(Variant.FromStructure<RolePermissionType>(
                    [
                        Allow(ObjectIds.WellKnownRole_Anonymous, granted),
                        Allow(ObjectIds.WellKnownRole_Operator, PermissionType.None)
                    ])));
            }
            finally
            {
                SetDefaults([]);
            }
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            void SetDefaults(ArrayOf<RolePermissionType> roles)
            {
                if (defaults != null)
                {
                    PropertyState<ArrayOf<RolePermissionType>> property = ofUser
                        ? defaults.DefaultUserRolePermissions!
                        : defaults.DefaultRolePermissions!;
                    property.Value = roles;
                    property.ClearChangeMasks(m_server.CurrentInstance.DefaultSystemContext, false);
                }
            }

            static RolePermissionType Allow(NodeId roleId, PermissionType permissions)
            {
                return new RolePermissionType { RoleId = roleId, Permissions = (uint)permissions };
            }
        }

        /// <summary>
        /// A property that cannot be looked up does not hide the EURange that follows it, and its
        /// failure counts when there is none.
        /// </summary>
        [Test]
        public async Task EuRangeIsFoundBehindAPropertyThatFailsAsync([Values] bool hasRange)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            raw.Overlays["Tools.Echo"] = _ => throw new ServiceResultException(StatusCodes.BadDeviceFailure);
            raw.ForgetReferences(LevelPath, ReferenceTypeIds.HasProperty);
            raw.Refer(LevelPath, ReferenceTypeIds.HasProperty, raw.Id("Tools.Echo"));
            if (hasRange)
            {
                raw.Refer(LevelPath, ReferenceTypeIds.HasProperty, raw.Id(LevelRangePath));
            }
            var items = new IMonitoredItem[1];
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                StoredMonitoredItem stored = StorePercentItem();

                await host.RestoreMonitoredItemsAsync([stored], items, new UserIdentity()).ConfigureAwait(false);
                MonitoredItemCreateResult created = await client
                    .MonitorAsync(raw.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);

                await ContinuedAsync(items[0], isServed: hasRange).ConfigureAwait(false);
                Assert.That(
                    created.StatusCode, Is.EqualTo(hasRange ? StatusCodes.Good : StatusCodes.BadDeviceFailure));
                if (hasRange)
                {
                    Assert.That(items[0].DataChangeItem!.ToStorableMonitoredItem().Range, Is.EqualTo(200));
                    await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
                }
            }
            finally
            {
                raw.ClearOverlays();
                raw.ForgetReferences(LevelPath, ReferenceTypeIds.HasProperty);
                raw.Refer(LevelPath, ReferenceTypeIds.HasProperty, raw.Id(LevelRangePath));
            }
        }

        /// <summary>
        /// A provider can return the last EURange it had together with a bad status. It is no range a
        /// deadband can rely on, as for a new item.
        /// </summary>
        [Test]
        public async Task EuRangeWithABadStatusIsNoRangeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            raw.Statuses[LevelRangePath] = StatusCodes.BadNoCommunication;
            try
            {
                var items = new IMonitoredItem[1];
                await host.RestoreMonitoredItemsAsync([StorePercentItem()], items, new UserIdentity())
                    .ConfigureAwait(false);
                await ContinuedAsync(items[0], isServed: false).ConfigureAwait(false);
                items[0].Dispose();

                MonitoredItemCreateResult created = await client
                    .MonitorAsync(raw.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
                Assert.That(StatusCode.IsBad(created.StatusCode), Is.True);
            }
            finally
            {
                raw.Statuses.Clear();
            }
        }

        /// <summary>
        /// A stored item brings the settings of the source it had. The host samples it nevertheless
        /// when that source reported its changes itself, and no faster than the variable supports.
        /// </summary>
        [Test]
        public async Task RestoredItemIsSampledAsTheProviderSupportsAsync([Values(0, 5000)] double minimumInterval)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            StoredMonitoredItem stored = StoreItem(raw.Id(SpeedPath), 1);
            stored.SourceSamplingInterval = 0;
            stored.SamplingInterval = 0;
            raw.MinimumSamplingIntervals[SpeedPath] = minimumInterval;
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([stored], items, new UserIdentity()).ConfigureAwait(false);

                Assert.That(stored.IsRestored, Is.True);
                await ContinuedAsync(items[0]).ConfigureAwait(false);
                double interval = items[0].DataChangeItem!.SamplingInterval;
                if (minimumInterval > 0)
                {
                    Assert.That(interval, Is.GreaterThanOrEqualTo(minimumInterval));
                }
                else
                {
                    Assert.That(interval, Is.Positive.And.LessThan(5000));
                    await SampledAsync(raw).ConfigureAwait(false);
                }
                await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
                Assert.That(raw.IsIntervalReadForUser, Is.False);
            }
            finally
            {
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// The first read of a restored item can take longer than its interval. It is not sampled
        /// meanwhile, because the older value could come last.
        /// </summary>
        [Test]
        public async Task RestoredItemIsNotSampledDuringItsFirstReadAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            raw.BeforeRead = async () =>
            {
                // the first read is the one of the interval.
                if (Interlocked.Increment(ref reads) == 2)
                {
                    entered.SetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
            };
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                    .ConfigureAwait(false);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await Task.Delay(500).ConfigureAwait(false);

                Assert.That(Volatile.Read(ref reads), Is.EqualTo(2));
            }
            finally
            {
                release.SetResult(true);
                raw.BeforeRead = null;
            }
            await SampledAsync(raw).ConfigureAwait(false);
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// The first value of a restored item is read when the server runs, which can be shortly before
        /// the next cycle of its group. The variable is read no faster than it supports nevertheless.
        /// </summary>
        [Test]
        public async Task SecondSampleOfARestoredItemKeepsTheIntervalAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var server = (ServerInternalData)m_server.CurrentInstance;
            var times = new ConcurrentQueue<long>();
            raw.MinimumSamplingIntervals[SpeedPath] = 1000;
            raw.BeforeRead = () =>
            {
                times.Enqueue(Stopwatch.GetTimestamp());
                return default;
            };
            var items = new IMonitoredItem[1];
            server.CurrentState = ServerState.Suspended;
            try
            {
                await host.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                    .ConfigureAwait(false);
                await Task.Delay(600).ConfigureAwait(false);
                server.CurrentState = ServerState.Running;
                var elapsed = Stopwatch.StartNew();
                // the interval, and two samples.
                while (times.Count < 3)
                {
                    Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The provider is not sampled.");
                    await Task.Delay(20).ConfigureAwait(false);
                }

                long[] reads = [.. times];
                double interval = (reads[2] - reads[1]) * 1000.0 / Stopwatch.Frequency;
                // less what a timer and the clock can be early.
                Assert.That(interval, Is.GreaterThan(900));
            }
            finally
            {
                server.CurrentState = ServerState.Running;
                raw.BeforeRead = null;
                raw.MinimumSamplingIntervals.Clear();
            }
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// The items of stored subscriptions are restored before the server runs. The provider is not
        /// read for them until then.
        /// </summary>
        [Test]
        public async Task RestoredItemIsNotSampledBeforeTheServerRunsAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var server = (ServerInternalData)m_server.CurrentInstance;
            var items = new IMonitoredItem[1];
            server.CurrentState = ServerState.Suspended;
            try
            {
                await host.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                    .ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
                Assert.That(raw.Received, Has.No.Member("Read " + SpeedPath));
            }
            finally
            {
                server.CurrentState = ServerState.Running;
            }
            await SampledAsync(raw).ConfigureAwait(false);
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// A node manager with nodes in memory reports the changes itself. When a raw provider replaces
        /// it, the host has to sample the items it takes over.
        /// </summary>
        [Test]
        public async Task ItemOfASourceThatReportsItsChangesIsSampledAfterTheTakeoverAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(CreateObservedFactory(new CountingObserver()))], timeout.Token)
                .ConfigureAwait(false);
            NodeManagerSlot slot = added.Registrations[0].Slot;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(
                NodeId.Create("Variable", ReloadNamespaceUri, m_server.CurrentInstance.NamespaceUris))
                .ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(1.0));

            DictionaryNodeProvider provider = null!;
            await ReplaceProviderAsync(
                slot,
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri) { ExtraVariable = "Variable" },
                timeout.Token).ConfigureAwait(false);

            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(5.0));
            provider.SetValue("Variable", Variant.From(6.0));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(6.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The value an item continues with comes before every sample of the replacement, and stands
        /// for the first one. The next one follows no earlier than the variable supports.
        /// </summary>
        [Test]
        public async Task TakeoverReadsNoSampleBesidesTheFirstValueAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(item.RevisedSamplingInterval, Is.LessThan(5000));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri) { InitialSpeed = 7.0 };
                    provider.MinimumSamplingIntervals[SpeedPath] = 60000;
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            await Task.Delay(500, timeout.Token).ConfigureAwait(false);
            // one before the replacement is published, and one when it takes the item over.
            Assert.That(provider.Received.Count(operation => operation == "Read " + SpeedPath), Is.EqualTo(2));
            Assert.That(provider.IsIntervalReadForUser, Is.False);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        private StoredMonitoredItem StorePercentItem()
        {
            StoredMonitoredItem stored = StoreItem(m_server.RawProvider.Id(LevelPath), 1);
            stored.OriginalFilter = Deadband(DeadbandType.Percent, 10);
            stored.FilterToUse = Deadband(DeadbandType.Percent, 10);
            stored.Range = 5;
            return stored;
        }

        /// <summary>
        /// Waits until the host samples a restored item, or until it finds that it cannot serve the item.
        /// </summary>
        private static async Task ContinuedAsync(IMonitoredItem item, bool isServed = true)
        {
            IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(item);
            var elapsed = Stopwatch.StartNew();
            while (isServed
                ? item.DataChangeItem!.MinimumSamplingInterval == 0
                : !binding.IsSourceUnavailable)
            {
                Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The host does not continue.");
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        private static async Task DeleteRestoredAsync(IAsyncNodeManager host, IMonitoredItem item)
        {
            using var context = new OperationContext(item);
            await host.DeleteMonitoredItemsAsync(
                context, NodeManagerOperations.CreateMonitoredItem([item], out _)).ConfigureAwait(false);
            item.Dispose();
        }
    }
}
