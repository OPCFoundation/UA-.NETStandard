// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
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
                    raw.Overlays[SpeedPath] = forUser
                        ? metadata => metadata.UserAccessLevel = AccessLevels.CurrentWrite
                        : Revoke(unreadable: true);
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
                raw.Overlays.Clear();
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// The provider can also revoke the access when the host asks for it after the read of a sample. That
        /// answer counts, for the permissions as for the AccessLevel.
        /// </summary>
        [Test]
        public async Task AccessRevokedAfterTheReadOfASampleHidesTheValueAsync(
            [Values] bool unreadable,
            [Values] bool enabled)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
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
                    raw.BeforeRead = null;
                    raw.SetValue(SpeedPath, Variant.From(100.0));
                    RevokeAt(raw, lookup: 1, unreadable);
                    return default;
                };
                if (enabled)
                {
                    await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);
                }

                DataValue denied = await client.NextAsync().ConfigureAwait(false);

                Assert.That(denied.StatusCode, Is.EqualTo(RevokedStatus(unreadable)));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                raw.BeforeRead = null;
                raw.BeforeMetadata = null;
                raw.Overlays.Clear();
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// A provider that throws while it is read for a sample fails the items it was read for: the client
        /// does not take the last value for the current one. The items go on when the provider works again.
        /// </summary>
        [Test]
        public async Task ItemReportsAFailedSampleAsync([Values] bool enabled)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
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
                raw.BeforeRead = () => throw new InvalidOperationException("The device is gone.");
                if (enabled)
                {
                    await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);
                }

                DataValue failed = await client.NextAsync().ConfigureAwait(false);

                Assert.That(failed.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(failed.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                raw.BeforeRead = null;
            }
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
        }

        /// <summary>
        /// The items the provider can still answer keep their values when it throws for another one that is
        /// sampled with them, while it is read or while the host asks it for the access.
        /// </summary>
        [Test]
        public async Task FailedSampleDoesNotAffectOtherItemsAsync([Values] bool duringTheCheck)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            await client.MonitorAsync(raw.Id(LevelPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            try
            {
                if (duringTheCheck)
                {
                    raw.Overlays[LevelPath] = _ => throw new InvalidOperationException("The device is gone.");
                }
                else
                {
                    raw.OnlyReadable = SpeedPath;
                }

                DataValue failed = await client.NextAsync().ConfigureAwait(false);
                Assert.That(failed.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                raw.SetValue(SpeedPath, Variant.From(43.0));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(43.0));
            }
            finally
            {
                raw.OnlyReadable = null;
                raw.Overlays.Clear();
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// The provider can throw whenever the host asks it for metadata around a sample: before the read, after
        /// it, and for the UserWriteMask also to find out about the permissions that limit it.
        /// </summary>
        [Test]
        public async Task ItemReportsAFailedLookupAsync(
            [Range(1, 6)] int lookup,
            [Values(Attributes.Value, Attributes.UserWriteMask)] uint attributeId)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            raw.Overlays[SpeedPath] = metadata => metadata.WriteMask = AttributeWriteMask.Description;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                await client.MonitorAsync(raw.Id(SpeedPath), attributeId: attributeId).ConfigureAwait(false);
                Variant expected = (await client.NextAsync().ConfigureAwait(false)).WrappedValue;
                int lookups = 0;
                // fails until the client has seen it: a good sample that follows sooner than the sampling
                // interval replaces the failed one in the queue.
                raw.BeforeMetadata = () => Interlocked.Increment(ref lookups) >= lookup
                    ? throw new InvalidOperationException("The device is gone.")
                    : default(ValueTask);

                DataValue failed = await client.NextAsync().ConfigureAwait(false);
                raw.BeforeMetadata = null;

                Assert.That(failed.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(failed.WrappedValue.IsNull, Is.True);
                DataValue next = await client.NextAsync().ConfigureAwait(false);
                Assert.That(next.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(next.WrappedValue, Is.EqualTo(expected));
            }
            finally
            {
                raw.BeforeMetadata = null;
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// Revokes the access to the variable when the host asks for metadata the given number of times
        /// from now on.
        /// </summary>
        private static void RevokeAt(DictionaryNodeProvider provider, int lookup, bool unreadable)
        {
            int lookups = 0;
            provider.BeforeMetadata = () =>
            {
                if (Interlocked.Increment(ref lookups) == lookup)
                {
                    provider.Overlays[SpeedPath] = Revoke(unreadable);
                }
                return default;
            };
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
                raw.Overlays.Clear();
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// The same for the EURange that a deadband refers to: the provider names the property, also when the node
        /// in its handle has no name.
        /// </summary>
        [Test]
        public async Task NodeInTheHandleOfTheEuRangeDoesNotAnswerForTheProviderAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            raw.HandleNode = new PropertyState(null) { NodeId = raw.Id(LevelRangePath) };
            try
            {
                MonitoredItemCreateResult item = await client
                    .MonitorAsync(raw.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                raw.HandleNode = null;
            }
        }

        /// <summary>
        /// The node in the handle does not describe the item either when its provider is gone: nothing tells
        /// then whether a filter fits.
        /// </summary>
        [Test]
        public async Task NodeInTheHandleDoesNotAnswerForAProviderThatIsGoneAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            provider.HandleNode = CreateReadableNode(provider);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            Assert.That(
                await client.ModifyAsync(item.MonitoredItemId, Deadband(DeadbandType.Absolute, 10))
                    .ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));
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
        /// samples, and from the one that is taken at once when an item is enabled. That also holds when
        /// only the node itself denies the access.
        /// </summary>
        [Test]
        public async Task ValueIsNotReadWithoutAccessAsync([Values] bool enabled, [Values] bool ofNode)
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
                raw.Overlays[SpeedPath] = metadata =>
                {
                    DenyAccess(metadata);
                    if (ofNode)
                    {
                        AllowUser(metadata);
                    }
                };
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

                raw.Overlays.Clear();
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// The provider can revoke the permission when the host asks it before a sample or after it. The value is
        /// not read for the subscriber after that.
        /// </summary>
        [Test]
        public async Task ValueIsNotReadAfterThePermissionEndedAsync([Values(1, 2)] int lookup)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Disabled).ConfigureAwait(false);
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            bool isReadAfterwards = false;
            try
            {
                raw.BeforeRead = () =>
                {
                    if (!raw.Overlays.IsEmpty)
                    {
                        Volatile.Write(ref isReadAfterwards, true);
                    }
                    return default;
                };
                RevokeAt(raw, lookup, unreadable: false);
                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);

                DataValue denied = await client.NextAsync().ConfigureAwait(false);

                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(Volatile.Read(ref isReadAfterwards), Is.False);
            }
            finally
            {
                raw.BeforeRead = null;
                raw.BeforeMetadata = null;
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// The permissions of the node also count for the samples of an attribute other than the Value, when
        /// the user is still granted them.
        /// </summary>
        [Test]
        public async Task PermissionsOfTheNodeHideTheSampleOfAnotherAttributeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(raw.Id(SpeedPath), null, Attributes.DisplayName).ConfigureAwait(false);
            Assert.That((await client.NextAsync().ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                raw.Overlays[SpeedPath] = metadata =>
                {
                    metadata.DisplayName = LocalizedText.From("Hidden");
                    DenyAccess(metadata);
                    AllowUser(metadata);
                };

                DataValue denied = await client.NextAsync().ConfigureAwait(false);

                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                raw.Overlays.Clear();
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
                raw.Overlays.Clear();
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
                raw.Overlays.Clear();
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
        /// The stop of the provider can come when a request has just completed its last item. Nothing
        /// samples that item, so the request does not answer that it was created.
        /// </summary>
        [Test]
        public async Task RequestThatEndsDuringTheStopCreatesNoItemAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ReloadNamespaceUri);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await using Subscriber other = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var goesOn = new ManualResetEventSlim();
            CancellationTokenRegistration registration = default;
            Task stop;
            MonitoredItemCreateResult item;
            using (var otherRead = new HeldRead(provider, LevelPath))
            {
                Task otherRequest;
                using (var read = new HeldRead(provider, SpeedPath))
                {
                    Task<MonitoredItemCreateResult> request = client.MonitorAsync(provider.Id(SpeedPath));
                    await read.Entered.WaitAsync(timeout.Token).ConfigureAwait(false);
                    // the request that came last is cancelled first. It holds up the stop, which has not
                    // reached the other request yet.
                    otherRequest = other.MonitorAsync(provider.Id(LevelPath));
                    await otherRead.Entered.WaitAsync(timeout.Token).ConfigureAwait(false);
                    registration = provider.LastReadToken.Register(() =>
                    {
                        stopping.SetResult(true);
                        goesOn.Wait(TimeSpan.FromSeconds(30));
                    });
                    stop = host.DeleteAddressSpaceAsync(timeout.Token).AsTask();
                    await stopping.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    read.Dispose();
                    item = await request.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                goesOn.Set();
                otherRead.Dispose();
                await otherRequest.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            await stop.ConfigureAwait(false);
            registration.Dispose();

            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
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
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// What an attribute of the user is read for.
        /// </summary>
        public enum ReadOfTheUser
        {
            /// <summary>The first value of a new item.</summary>
            FirstValue,

            /// <summary>A sample.</summary>
            Sample,

            /// <summary>The first value of an item that a replacement takes over.</summary>
            Takeover
        }

        /// <summary>
        /// The provider can restrict the user after it was read for an attribute of the user. The last thing it
        /// tells limits the value that is reported.
        /// </summary>
        [Test]
        public async Task LastAnswerLimitsAnAttributeOfTheUserAsync(
            [Values] ReadOfTheUser read,
            [Values(Attributes.UserAccessLevel, Attributes.UserWriteMask)] uint attributeId)
        {
            const AttributeWriteMask names = AttributeWriteMask.DisplayName | AttributeWriteMask.Description;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = Create(restricts: read == ReadOfTheUser.FirstValue), timeout.Token)
                .ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(SpeedPath), attributeId: attributeId).ConfigureAwait(false);
            if (read != ReadOfTheUser.FirstValue)
            {
                Assert.That(
                    (await client.NextAsync().ConfigureAwait(false)).WrappedValue,
                    Is.EqualTo(ToValue(AccessLevels.None, AttributeWriteMask.None)));
            }
            if (read == ReadOfTheUser.Sample)
            {
                Restrict(provider);
            }
            else if (read == ReadOfTheUser.Takeover)
            {
                await ReplaceProviderAsync(slot, () => Create(restricts: true), timeout.Token).ConfigureAwait(false);
            }

            Assert.That(
                (await client.NextAsync().ConfigureAwait(false)).WrappedValue,
                Is.EqualTo(ToValue(AccessLevels.CurrentRead, AttributeWriteMask.DisplayName)));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            DictionaryNodeProvider Create(bool restricts)
            {
                var created = new DictionaryNodeProvider(ReloadNamespaceUri);
                if (restricts)
                {
                    Restrict(created);
                }
                else
                {
                    created.Overlays[SpeedPath] = metadata => Allow(metadata, AccessLevels.None, AttributeWriteMask.None);
                }
                return created;
            }

            // only the first answer after a read allows the user everything.
            void Restrict(DictionaryNodeProvider restricted)
            {
                int answers = 0;
                restricted.AfterRead = _ =>
                {
                    Volatile.Write(ref answers, 0);
                    return default;
                };
                restricted.Overlays[SpeedPath] = metadata =>
                {
                    if (Interlocked.Increment(ref answers) == 1)
                    {
                        Allow(metadata, AccessLevels.CurrentReadOrWrite, names);
                    }
                    else
                    {
                        Allow(metadata, AccessLevels.CurrentRead, AttributeWriteMask.DisplayName);
                    }
                };
            }

            void Allow(NodeMetadata metadata, byte access, AttributeWriteMask mask)
            {
                AllowWriteAttribute(metadata);
                metadata.AccessLevel = AccessLevels.CurrentReadOrWrite;
                metadata.UserAccessLevel = access;
                metadata.WriteMask = names;
                metadata.UserWriteMask = mask;
            }

            Variant ToValue(byte access, AttributeWriteMask mask)
            {
                return attributeId == Attributes.UserAccessLevel ? Variant.From(access) : Variant.From((uint)mask);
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

                // the host refuses what the metadata of this user does not allow.
                raw.Overlays[SpeedPath] += metadata =>
                {
                    metadata.UserAccessLevel = AccessLevels.CurrentRead;
                    metadata.UserWriteMask = AttributeWriteMask.DisplayName;
                };
                raw.Overlays["Tools.Echo"] += metadata => metadata.UserExecutable = false;
                await ExpectAsync(AccessLevels.CurrentRead, AttributeWriteMask.DisplayName, false)
                    .ConfigureAwait(false);
            }
            finally
            {
                raw.OwnAttributes.Clear();
                raw.Overlays.Clear();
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
        /// also applies the permissions the provider describes for the user, and their defaults. A role the
        /// user does not have is left out, also when the node grants it what the provider answers.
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
            ArrayOf<RolePermissionType> nodeRoles =
            [
                Allow(ObjectIds.WellKnownRole_Anonymous, granted),
                Allow(ObjectIds.WellKnownRole_Operator, PermissionType.Call)
            ];
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri);
                    provider.Overlays[SpeedPath] = metadata =>
                    {
                        metadata.RolePermissions = ofNamespace || ofUser ? [] : nodeRoles;
                        metadata.UserRolePermissions = !isAnswered ? claimed : ofUser && !ofNamespace ? nodeRoles : [];
                    };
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
                    [Allow(ObjectIds.WellKnownRole_Anonymous, granted)])));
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
        /// A user is not told about a permission that the node itself does not grant, although the user is
        /// granted it.
        /// </summary>
        [Test]
        public async Task UserRolePermissionsAreLimitedToThoseOfTheNodeAsync([Values] bool isAnswered)
        {
            ArrayOf<RolePermissionType> granted =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)(PermissionType.Browse | PermissionType.ReadRolePermissions)
                }
            ];
            DictionaryNodeProvider raw = m_server.RawProvider;
            var claimed = new NodeMetadata(null, raw.Id(SpeedPath));
            AllowUser(claimed);
            try
            {
                raw.Overlays[SpeedPath] = metadata =>
                {
                    metadata.RolePermissions = granted;
                    AllowUser(metadata);
                };
                if (isAnswered)
                {
                    raw.OwnAttributes[Attributes.UserRolePermissions] =
                        Variant.FromStructure(claimed.UserRolePermissions);
                }

                DataValue result = await ReadAttributeAsync(raw.Id(SpeedPath), Attributes.UserRolePermissions)
                    .ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.WrappedValue, Is.EqualTo(Variant.FromStructure(granted)));
            }
            finally
            {
                raw.OwnAttributes.Clear();
                raw.Overlays.Clear();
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
                raw.Overlays.Clear();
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
        public async Task RestoredItemIsSampledAsTheProviderSupportsAsync(
            [Values(0.0, double.NaN, 5000.0)] double minimumInterval)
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
                // the interval, and two samples.
                await ReadTimesAsync(times, 3).ConfigureAwait(false);

                AssertIntervals(times.Skip(1), 1000);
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
        /// The group an item joins samples its other items soon after the first value of the new one, which
        /// it leaves out then: the variable is read no faster than it supports.
        /// </summary>
        [Test]
        public async Task ItemThatJoinsAGroupKeepsItsIntervalAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            var sampled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var times = new ConcurrentQueue<long>();
            int reads = 0;
            raw.MinimumSamplingIntervals[SpeedPath] = 1000;
            raw.MinimumSamplingIntervals[LevelPath] = 1000;
            raw.BeforeReadOf[LevelPath] = () =>
            {
                // after the interval and the first value: a cycle of the group.
                if (Interlocked.Increment(ref reads) == 3)
                {
                    sampled.SetResult(true);
                }
                return default;
            };
            raw.BeforeReadOf[SpeedPath] = () =>
            {
                times.Enqueue(Stopwatch.GetTimestamp());
                return default;
            };
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                await client.MonitorAsync(raw.Id(LevelPath)).ConfigureAwait(false);
                await sampled.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                // the interval, and two samples.
                await ReadTimesAsync(times, 3).ConfigureAwait(false);

                AssertIntervals(times.Skip(1), 1000);
            }
            finally
            {
                raw.BeforeReadOf.Clear();
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// The host does not make up for the samples it missed during a slow read when the variable tells
        /// how fast it may be sampled: that would read it several times in a row.
        /// </summary>
        [Test]
        public async Task LateSampleIsNotFollowedBySamplesInARowAsync()
        {
            const double minimumInterval = 500;
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            var times = new ConcurrentQueue<long>();
            raw.MinimumSamplingIntervals[SpeedPath] = minimumInterval;
            raw.BeforeReadOf[SpeedPath] = async () =>
            {
                times.Enqueue(Stopwatch.GetTimestamp());
                // the first two reads are the ones of the interval and of the first value.
                if (times.Count == 3)
                {
                    await Task.Delay(1300).ConfigureAwait(false);
                }
            };
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                await ReadTimesAsync(times, 6).ConfigureAwait(false);

                AssertIntervals(times.Skip(1), minimumInterval);
            }
            finally
            {
                raw.BeforeReadOf.Clear();
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// A restored item can belong to a session by the time its first value was read. That session has
        /// no use for the value that was read before, so the provider is read again at once.
        /// </summary>
        [Test]
        public async Task RestoredItemIsSampledAtOnceForItsNewSessionAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var subscription = new Mock<ISubscription>();
            subscription.SetupGet(value => value.Session).Returns(SubscriptionOf(client)!.Session);
            var items = new IMonitoredItem[1];
            var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            raw.MinimumSamplingIntervals[SpeedPath] = 60000;
            raw.BeforeRead = async () =>
            {
                // the interval, and then the value.
                if (Interlocked.Increment(ref reads) == 2)
                {
                    await restored.Task.ConfigureAwait(false);
                    items[0].SubscriptionCallback = subscription.Object;
                }
            };
            try
            {
                await host.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                    .ConfigureAwait(false);
                restored.SetResult(true);
                var elapsed = Stopwatch.StartNew();
                while (Volatile.Read(ref reads) < 4)
                {
                    Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The item is not sampled.");
                    await Task.Delay(20).ConfigureAwait(false);
                }
                await Task.Delay(300).ConfigureAwait(false);

                Assert.That(Volatile.Read(ref reads), Is.EqualTo(4));
            }
            finally
            {
                raw.BeforeRead = null;
                raw.MinimumSamplingIntervals.Clear();
            }
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// A restored item has no secure channel that the restrictions of the EURange could be checked for. That
        /// happens as soon as it belongs to a session.
        /// </summary>
        [Test]
        public async Task RestrictedEuRangeOfARestoredItemIsCheckedForItsSessionAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var subscription = new Mock<ISubscription>();
            subscription.SetupGet(value => value.Session).Returns(SubscriptionOf(client)!.Session);
            var items = new IMonitoredItem[1];
            raw.Overlays[LevelRangePath] =
                metadata => metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
            try
            {
                await host.RestoreMonitoredItemsAsync([StorePercentItem()], items, new UserIdentity())
                    .ConfigureAwait(false);
                await ContinuedAsync(items[0]).ConfigureAwait(false);
                Assert.That(StoredStatus(), Is.EqualTo(StatusCodes.Good));

                items[0].SubscriptionCallback = subscription.Object;

                var elapsed = Stopwatch.StartNew();
                while (StoredStatus() != StatusCodes.BadDeadbandFilterInvalid)
                {
                    Assert.That(
                        elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The session may use the EURange.");
                    await Task.Delay(20).ConfigureAwait(false);
                }
            }
            finally
            {
                raw.Overlays.Clear();
            }
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);

            StatusCode StoredStatus()
            {
                return items[0].DataChangeItem!.ToStorableMonitoredItem().LastError?.StatusCode ?? StatusCodes.Good;
            }
        }

        /// <summary>
        /// The first value of a new item does not count when the grants of the session change while it is
        /// read. The item is sampled at once then, and not an interval later.
        /// </summary>
        [Test]
        public async Task FirstValueReadForOutdatedGrantsIsReadAgainAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            int reads = 0;
            raw.MinimumSamplingIntervals[SpeedPath] = 60000;
            raw.BeforeReadOf[SpeedPath] = () =>
            {
                // the first read is the one of the interval.
                if (Interlocked.Increment(ref reads) == 2)
                {
                    ChangeRoles();
                }
                return default;
            };
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);

                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(3));
            }
            finally
            {
                raw.BeforeReadOf.Clear();
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// The same for an item that a replacement takes over: another session can take over the subscription
        /// while the replacement is read, or the grants of the session change.
        /// </summary>
        [Test]
        public async Task ItemThatMovesDuringTheTakeoverIsSampledAtOnceAsync([Values] bool isTransferred)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await source.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            int reads = 0;

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    var next = new DictionaryNodeProvider(ReloadNamespaceUri) { InitialSpeed = 7.0 };
                    next.MinimumSamplingIntervals[SpeedPath] = 60000;
                    next.BeforeRead = async () =>
                    {
                        // the interval, and then the value.
                        if (Interlocked.Increment(ref reads) != 2)
                        {
                            return;
                        }
                        if (isTransferred)
                        {
                            await destination.TransferAsync(source).WaitAsync(timeout.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            ChangeRoles();
                        }
                    };
                    return next;
                },
                timeout.Token).ConfigureAwait(false);

            Subscriber owner = isTransferred ? destination : source;
            Assert.That(await owner.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            Assert.That(Volatile.Read(ref reads), Is.EqualTo(4));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// Changes the roles of the server for a moment, so that the grants of every session are outdated.
        /// </summary>
        private void ChangeRoles()
        {
            IRoleManager roles = m_server.CurrentInstance.RoleManager;
            var rule = new IdentityMappingRuleType
            {
                CriteriaType = IdentityCriteriaType.UserName,
                Criteria = nameof(ChangeRoles)
            };
            Assert.That(ServiceResult.IsGood(roles.AddIdentity(ObjectIds.WellKnownRole_Observer, rule)), Is.True);
            Assert.That(ServiceResult.IsGood(roles.RemoveIdentity(ObjectIds.WellKnownRole_Observer, rule)), Is.True);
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
        /// for the first one. The next one follows no earlier than the variable supports, so the check
        /// before the replacement is published does not read the value.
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
            Assert.That(provider.Received.Count(operation => operation == "Read " + SpeedPath), Is.EqualTo(1));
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
