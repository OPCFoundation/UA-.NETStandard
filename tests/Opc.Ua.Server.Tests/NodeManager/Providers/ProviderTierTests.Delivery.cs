// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// How the values a raw provider reports to its monitored items reach the subscriber.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// A provider reports the values of its items at any time, so the access is checked for
        /// every value.
        /// </summary>
        [Test]
        public async Task ReportedValuesFollowTheCurrentAccessOfTheSubscriberAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            StatusCode created = await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            Assert.That(created, Is.EqualTo(StatusCodes.Good));
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(1.0));

            provider.Push(2.0);
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(2.0));

            await DeniedAsync(
                metadata => metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions,
                StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
            await DeniedAsync(
                metadata => metadata.AccessLevel = AccessLevels.CurrentWrite,
                StatusCodes.BadNotReadable).ConfigureAwait(false);
            await DeniedAsync(
                _ => throw new InvalidOperationException("The backend is gone."),
                StatusCodes.BadUnexpectedError).ConfigureAwait(false);

            provider.Push(4.0);
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(4.0));

            async Task DeniedAsync(Action<NodeMetadata> overlay, StatusCode expected)
            {
                provider.Overlay = overlay;
                try
                {
                    provider.Push(3.0);
                }
                finally
                {
                    provider.Overlay = null;
                }
                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.StatusCode, Is.EqualTo(expected));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
        }

        /// <summary>
        /// The provider can revoke the permission of a user, or the AccessLevel, whenever the host asks it
        /// during the check of a value. The last answer counts, so the value is not delivered.
        /// </summary>
        [Test]
        public async Task AccessRevokedDuringTheCheckHidesTheValueAsync(
            [Values(1, 2, 3)] int lookup, [Values] bool revokesPermission)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);
            int lookups = 0;
            provider.BeforeMetadata = () =>
            {
                if (Interlocked.Increment(ref lookups) == lookup)
                {
                    provider.Overlay = revokesPermission
                        ? RevokePermissions
                        : metadata => metadata.AccessLevel = AccessLevels.CurrentWrite;
                }
            };
            try
            {
                provider.Push(7.0);

                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.WrappedValue.IsNull, Is.True);
                // the last lookup asks for the node: the user was still allowed to read it before.
                Assert.That(denied.StatusCode, Is.EqualTo(
                    revokesPermission ? StatusCodes.BadUserAccessDenied : StatusCodes.BadNotReadable));
            }
            finally
            {
                provider.BeforeMetadata = null;
                provider.Overlay = null;
            }
        }

        /// <summary>
        /// The node can become unreadable for everybody while the provider finds out what the user may do. The
        /// value is not delivered then, although the provider still allows that user the access.
        /// </summary>
        [Test]
        public async Task AccessOfTheNodeThatEndsDuringTheCheckHidesTheValueAsync(
            [Values(1, 2)] int lookup, [Values] bool isSlow, [Values] bool revokesPermission)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);
            int lookups = 0;
            bool isRevoked = false;
            provider.BeforeAnswer = async (user, metadata) =>
            {
                if (user == null)
                {
                    if (!Volatile.Read(ref isRevoked))
                    {
                        return;
                    }
                    if (revokesPermission)
                    {
                        metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
                    }
                    else
                    {
                        metadata.AccessLevel = AccessLevels.CurrentWrite;
                    }
                }
                else if (Interlocked.Increment(ref lookups) == lookup)
                {
                    if (isSlow)
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                    }
                    Volatile.Write(ref isRevoked, true);
                }
            };
            try
            {
                provider.Push(7.0);

                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.StatusCode, Is.EqualTo(
                    revokesPermission ? StatusCodes.BadUserAccessDenied : StatusCodes.BadNotReadable));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                provider.BeforeAnswer = null;
            }
        }

        /// <summary>
        /// A provider can tell with the result of the read that the value of an attribute of the user is
        /// uncertain.
        /// </summary>
        [Test]
        public async Task UncertainAttributeOfTheUserKeepsItsStatusAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            provider.UserValue = _ => Variant.From(AccessLevels.CurrentRead);
            provider.UserResult = new ServiceResult(StatusCodes.UncertainLastUsableValue);
            try
            {
                await client.MonitorAsync(provider.Sensor, attributeId: Attributes.UserAccessLevel)
                    .ConfigureAwait(false);

                DataValue uncertain = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(uncertain.StatusCode, Is.EqualTo(StatusCodes.UncertainLastUsableValue));
                Assert.That(uncertain.WrappedValue, Is.EqualTo(Variant.From(AccessLevels.CurrentRead)));
            }
            finally
            {
                provider.UserValue = null;
                provider.UserResult = null;
            }
        }

        /// <summary>
        /// The permissions of the node also count for an attribute other than the Value, when the metadata for
        /// the user still grants them.
        /// </summary>
        [Test]
        public async Task PermissionsOfTheNodeHideAnotherAttributeAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            Assert.That(
                await client.MonitorAsync(provider.Sensor, attributeId: Attributes.DisplayName).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
            await client.PublishAsync(1).ConfigureAwait(false);
            provider.BeforeAnswer = (user, metadata) =>
            {
                if (user == null)
                {
                    metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
                }
                return default;
            };
            try
            {
                provider.Push(Variant.From(new LocalizedText("Hidden")));

                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                provider.BeforeAnswer = null;
            }
        }

        /// <summary>
        /// The defaults of the namespace can take time to read, and the provider can change the access
        /// meanwhile. They are read before the provider is asked for the last time.
        /// </summary>
        [Test]
        public async Task AccessThatEndsWhileTheDefaultsAreReadHidesTheValueAsync(
            [Values(1, 2)] int read, [Values] bool revokesPermission)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            NamespaceMetadataState defaults = await GetPushingDefaultsAsync().ConfigureAwait(false);
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);
            int reads = 0;
            try
            {
                defaults.DefaultAccessRestrictions!.ValueSource = VariableValueSource.Callback(
                    (NodeCallbackContext _, BaseVariableState _, ref Variant _) =>
                    {
                        if (Interlocked.Increment(ref reads) == read)
                        {
                            provider.Overlay = revokesPermission
                                ? RevokePermissions
                                : metadata => metadata.AccessLevel = AccessLevels.CurrentWrite;
                        }
                        return ServiceResult.Good;
                    });
                provider.Push(7.0);

                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.WrappedValue.IsNull, Is.True);
                Assert.That(denied.StatusCode, Is.EqualTo(
                    revokesPermission ? StatusCodes.BadUserAccessDenied : StatusCodes.BadNotReadable));
            }
            finally
            {
                defaults.DefaultAccessRestrictions!.ValueSource = VariableValueSource.Stored;
                provider.Overlay = null;
            }
        }

        /// <summary>
        /// The defaults of the namespace can also change while the provider is asked. The new ones count.
        /// </summary>
        [Test]
        public async Task DefaultsThatChangeWhileTheProviderIsAskedHideTheValueAsync([Values(1, 2, 3)] int lookup)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            NamespaceMetadataState defaults = await GetPushingDefaultsAsync().ConfigureAwait(false);
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);
            int lookups = 0;
            provider.BeforeMetadata = () =>
            {
                if (Interlocked.Increment(ref lookups) == lookup)
                {
                    SetRestrictions(AccessRestrictionType.EncryptionRequired);
                }
            };
            try
            {
                provider.Push(7.0);

                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.WrappedValue.IsNull, Is.True);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
            }
            finally
            {
                provider.BeforeMetadata = null;
                SetRestrictions(AccessRestrictionType.None);
            }
            provider.Push(8.0);
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(8.0));

            void SetRestrictions(AccessRestrictionType restrictions)
            {
                defaults.DefaultAccessRestrictions!.Value = (ushort)restrictions;
                defaults.ClearChangeMasks(m_server.CurrentInstance.DefaultSystemContext, true);
            }
        }

        private async Task<NamespaceMetadataState> GetPushingDefaultsAsync()
        {
            IServerInternal server = m_server.CurrentInstance;
            NamespaceMetadataState? defaults = await server.NamespaceMetadata!
                .CreateNamespaceMetadataStateAsync(PushingNodeProvider.NamespaceUri).ConfigureAwait(false);
            Assert.That(defaults, Is.Not.Null);
            if (defaults!.DefaultAccessRestrictions == null)
            {
                defaults.AddDefaultAccessRestrictions(server.DefaultSystemContext);
            }
            return defaults;
        }

        /// <summary>
        /// The same for an attribute that the host reads for the user during the check.
        /// </summary>
        [Test]
        public async Task PermissionRevokedWhileAnAttributeOfTheUserIsReadHidesItAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            provider.UserValue = _ => Variant.From(AccessLevels.CurrentRead);
            try
            {
                await client.MonitorAsync(provider.Sensor, attributeId: Attributes.UserAccessLevel)
                    .ConfigureAwait(false);
                await client.PublishAsync(1).ConfigureAwait(false);
                provider.UserValue = _ =>
                {
                    provider.Overlay = RevokePermissions;
                    return Variant.From(AccessLevels.CurrentReadOrWrite);
                };
                provider.Push(Variant.From(AccessLevels.CurrentReadOrWrite));

                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.WrappedValue.IsNull, Is.True);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }
            finally
            {
                provider.UserValue = null;
                provider.Overlay = null;
            }
        }

        private static void RevokePermissions(NodeMetadata metadata)
        {
            metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
            metadata.UserRolePermissions = DictionaryNodeProvider.SecretPermissions;
        }

        /// <summary>
        /// An item on a node that is not readable is created and reports why (OPC 10000-4 5.13.2.1).
        /// </summary>
        [Test]
        public async Task ItemOnANodeThatIsNotReadableReportsTheStatusOnlyAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            provider.Overlay = metadata => metadata.AccessLevel = AccessLevels.CurrentWrite;
            try
            {
                StatusCode created = await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
                Assert.That(created, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                provider.Overlay = null;
            }
            List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
            Assert.That(values, Has.Count.EqualTo(1));
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(values[0].WrappedValue.IsNull, Is.True);
        }

        /// <summary>
        /// Values that wait for a check keep their order, also when the identity of the session
        /// has to be checked again before they are delivered.
        /// </summary>
        [Test]
        public async Task ValuesThatWaitForTheCheckKeepTheirOrderAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);

            using (HoldBackMetadata(provider))
            {
                for (int ii = 2; ii <= 5; ii++)
                {
                    provider.Push(ii);
                }
                Session.Resolve(client.Session)!.MarkIdentityStale();
            }
            List<DataValue> values = await client.PublishAsync(4).ConfigureAwait(false);
            Assert.That(values.Select(Value), Is.EqualTo(s_waitingValues));
        }

        /// <summary>
        /// A provider that is removed is not stopped while the access to one of its values is checked:
        /// the check asks the provider.
        /// </summary>
        [Test]
        public async Task ProviderIsNotStoppedDuringTheCheckOfItsValuesAsync()
        {
            const string namespaceUri = "urn:opcfoundation.org:tests:providers:removedwhilechecking";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var provider = new PushingNodeProvider(namespaceUri) { FirstValue = 1.0 };
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Add(NodeProviders.CreateFactory((context, configuration) => provider, namespaceUri))],
                timeout.Token).ConfigureAwait(false);
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);
            Task removal;
            using (HoldBackMetadata(provider))
            {
                provider.Push(2.0);
                Assert.That(provider.IsCheckingDelivery, Is.True);
                // a provider stays as long as its nodes are monitored.
                await client.DeleteAsync().ConfigureAwait(false);
                removal = m_server.NodeManagerLifecycle.ApplyAsync(
                    [LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token).AsTask();
                await Task.WhenAny(provider.Stopped, Task.Delay(500, timeout.Token)).ConfigureAwait(false);
                Assert.That(provider.Stopped.IsCompleted, Is.False);
            }
            await removal.ConfigureAwait(false);
            await provider.Stopped.WaitAsync(timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The server drops what it queued for an earlier identity of the session, also when the
        /// identity changes before the item is part of its subscription.
        /// </summary>
        [Test]
        public async Task FirstValueOfAnEarlierIdentityIsNotDeliveredAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            provider.AfterFirstValue = () => Session.Resolve(client.Session)!.MarkIdentityStale();
            try
            {
                Assert.That(
                    await client.MonitorAsync(provider.Sensor).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                provider.AfterFirstValue = null;
            }
            provider.Push(2.0);
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(2.0));
        }

        /// <summary>
        /// The UserWriteMask of a notification is the one a Read of the subscriber returns.
        /// </summary>
        [Test]
        public async Task ReportedUserWriteMaskIsRestrictedToThePermissionsOfTheSubscriberAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            uint mask = 0;
            provider.UserValue = _ => Variant.From(mask);
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            provider.Overlay = Allow(PermissionType.Browse | PermissionType.WriteAttribute);
            try
            {
                await client.MonitorAsync(provider.Sensor, attributeId: Attributes.UserWriteMask).ConfigureAwait(false);
                DataValue first = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(first.WrappedValue, Is.EqualTo(Variant.From(0u)));

                mask = (uint)(AttributeWriteMask.DisplayName | AttributeWriteMask.RolePermissions);
                provider.Push(Variant.From(mask));
                DataValue writable = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(writable.WrappedValue, Is.EqualTo(Variant.From((uint)AttributeWriteMask.DisplayName)));

                provider.Overlay = Allow(PermissionType.Browse);
                provider.Push(Variant.From(mask));
                DataValue readOnly = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(readOnly.WrappedValue, Is.EqualTo(Variant.From(0u)));
            }
            finally
            {
                provider.Overlay = null;
                provider.UserValue = null;
            }

            static Action<NodeMetadata> Allow(PermissionType permissions)
            {
                return metadata =>
                {
                    metadata.WriteMask = AttributeWriteMask.DisplayName | AttributeWriteMask.RolePermissions;
                    metadata.RolePermissions =
                    [
                        new RolePermissionType
                        {
                            RoleId = ObjectIds.WellKnownRole_Anonymous,
                            Permissions = (uint)permissions
                        }
                    ];
                };
            }
        }

        /// <summary>
        /// A provider reports an attribute whose value depends on the user without knowing who the
        /// user is when the value is delivered. The client gets what that user reads.
        /// </summary>
        [TestCase(Attributes.UserWriteMask)]
        [TestCase(Attributes.UserAccessLevel)]
        [TestCase(Attributes.UserRolePermissions)]
        public async Task ValueOfAnEarlierUserIsReadAgainForTheCurrentOneAsync(uint attributeId)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            Variant ofFirst = UserValue(attributeId, PermissionType.Browse | PermissionType.Read);
            Variant ofSecond = UserValue(attributeId, PermissionType.Browse);
            Variant current = ofFirst;
            provider.Overlay = metadata =>
            {
                metadata.WriteMask = AttributeWriteMask.DisplayName | AttributeWriteMask.Description;
                metadata.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_Anonymous,
                        Permissions = (uint)(PermissionType.Browse |
                            PermissionType.Read |
                            PermissionType.ReadRolePermissions |
                            PermissionType.WriteAttribute)
                    }
                ];
            };
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            int reads = 0;
            provider.UserValue = context =>
            {
                Assert.That(context.Session, Is.SameAs(client.Session));
                Variant value = current;
                if (Interlocked.Increment(ref reads) == 1)
                {
                    // the user of the session changes before the check completes.
                    current = ofSecond;
                    Session.Resolve(client.Session)!.MarkIdentityStale();
                }
                return value;
            };
            try
            {
                Assert.That(
                    await client.MonitorAsync(provider.Sensor, attributeId: attributeId).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));

                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values, Has.Count.EqualTo(1));
                Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(values[0].WrappedValue, Is.EqualTo(ofSecond));
                Assert.That(reads, Is.GreaterThanOrEqualTo(2));
            }
            finally
            {
                provider.UserValue = null;
                provider.Overlay = null;
            }

            static Variant UserValue(uint attributeId, PermissionType permissions)
            {
                return attributeId switch
                {
                    Attributes.UserWriteMask => Variant.From((uint)(permissions.HasFlag(PermissionType.Read)
                        ? AttributeWriteMask.DisplayName
                        : AttributeWriteMask.Description)),
                    Attributes.UserAccessLevel => Variant.From(permissions.HasFlag(PermissionType.Read)
                        ? AccessLevels.CurrentRead
                        : AccessLevels.None),
                    _ => Variant.FromStructure<RolePermissionType>(
                    [
                        new RolePermissionType
                        {
                            RoleId = ObjectIds.WellKnownRole_Anonymous,
                            Permissions = (uint)permissions
                        }
                    ])
                };
            }
        }

        /// <summary>
        /// A provider that reports the next change while the last one is read does not keep the values
        /// from the client: every value the host read is delivered, in order.
        /// </summary>
        [Test]
        public async Task UserValuesThatChangeDuringTheirReadAreDeliveredAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.Overlay = metadata =>
            {
                // the host limits what the provider answers to the bits of the node.
                metadata.WriteMask = AttributeWriteMask.AccessLevel | AttributeWriteMask.ArrayDimensions;
                metadata.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_Anonymous,
                        Permissions = (uint)(PermissionType.Browse | PermissionType.WriteAttribute)
                    }
                ];
            };
            uint mask = 0;
            provider.UserValue = _ => Variant.From(mask);
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            try
            {
                await client.MonitorAsync(provider.Sensor, attributeId: Attributes.UserWriteMask).ConfigureAwait(false);
                await client.PublishAsync(1).ConfigureAwait(false);

                provider.UserValue = _ =>
                {
                    uint read = mask;
                    if (mask < 3)
                    {
                        mask++;
                        provider.Push(Variant.From(mask));
                    }
                    return Variant.From(read);
                };
                mask = 1;
                provider.Push(Variant.From(mask));

                List<DataValue> values = await client.PublishAsync(3).ConfigureAwait(false);
                Assert.That(values.Select(value => (uint)value.WrappedValue), Is.EqualTo(s_changingMasks));
            }
            finally
            {
                provider.Overlay = null;
                provider.UserValue = null;
            }
        }

        private static readonly uint[] s_changingMasks = [1, 2, 3];

        /// <summary>
        /// A provider that cannot read an attribute it reports for the user causes a Bad status, not
        /// the value it reported.
        /// </summary>
        [Test]
        public async Task UserAttributeTheProviderCannotReadReportsTheErrorAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);

            await client.MonitorAsync(provider.Sensor, attributeId: Attributes.UserWriteMask).ConfigureAwait(false);

            DataValue value = (await client.PublishAsync(1).ConfigureAwait(false))[0];
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.BadAttributeIdInvalid));
            Assert.That(value.WrappedValue.IsNull, Is.True);
        }

        /// <summary>
        /// A value that still waits when the client disables the item does not appear when the
        /// client enables it again.
        /// </summary>
        [Test]
        public async Task ValuesThatWaitWhenTheItemIsDisabledAreDroppedAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);

            using (HoldBackMetadata(provider))
            {
                provider.Push(2.0);
                provider.Push(3.0);
                await client.SetModeAsync(MonitoringMode.Disabled).ConfigureAwait(false);
                provider.Push(4.0);
                await client.SetModeAsync(MonitoringMode.Reporting).ConfigureAwait(false);
                provider.Push(5.0);
            }
            List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
            Assert.That(values.Select(Value), Is.EqualTo(s_enabledValues));
        }

        /// <summary>
        /// The sampling interval applies to the time a value was reported, however long the check
        /// of the access takes.
        /// </summary>
        [Test]
        public async Task ValuesThatWaitAreSampledByTheTimeTheyWereReportedAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            provider.SamplingInterval = 50;
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
                await client.PublishAsync(1).ConfigureAwait(false);
                using (HoldBackMetadata(provider))
                {
                    for (int ii = 2; ii <= 5; ii++)
                    {
                        // longer than the interval, so every value is a sample of its own.
                        await Task.Delay(120).ConfigureAwait(false);
                        provider.Push(ii);
                    }
                }
                List<DataValue> samples = await client.PublishAsync(4).ConfigureAwait(false);
                Assert.That(samples.Select(Value), Is.EqualTo(s_waitingValues));
            }
            finally
            {
                provider.SamplingInterval = 0;
            }
        }

        /// <summary>
        /// Values that come before the next sample is due replace each other while they wait, so
        /// they cause no overflow.
        /// </summary>
        [Test]
        public async Task ValuesWithinASamplingIntervalReplaceEachOtherWhileTheyWaitAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            provider.SamplingInterval = 1000;
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                await client.MonitorAsync(provider.Sensor, queueSize: 2).ConfigureAwait(false);
                await client.PublishAsync(1).ConfigureAwait(false);
                using (HoldBackMetadata(provider))
                {
                    for (int ii = 2; ii <= 100; ii++)
                    {
                        provider.Push(ii);
                    }
                }
                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                // one sample, or two when the next one became due in between.
                Assert.That(values, Has.Count.LessThanOrEqualTo(2));
                Assert.That(Value(values[^1]), Is.EqualTo(100.0));
                Assert.That(values.Exists(value => value.StatusCode.Overflow), Is.False);
            }
            finally
            {
                provider.SamplingInterval = 0;
            }
        }

        /// <summary>
        /// More values than the queue holds follow its discard policy and report the loss, also
        /// when they wait for the check.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ValuesThatWaitFollowTheDiscardPolicyAsync(bool discardOldest)
        {
            const int queueSize = 20;
            const int pushed = 50;
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 0.0;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor, queueSize, discardOldest).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);

            using (HoldBackMetadata(provider))
            {
                for (int ii = 1; ii <= pushed; ii++)
                {
                    provider.Push(ii);
                }
            }
            List<DataValue> values = await client.PublishAsync(queueSize).ConfigureAwait(false);

            // OPC 10000-4 7.21: the oldest values go, or the newest value replaces the last one.
            IEnumerable<int> expected = discardOldest
                ? Enumerable.Range(pushed - queueSize + 1, queueSize)
                : Enumerable.Range(1, queueSize - 1).Append(pushed);
            Assert.That(values.Select(Value), Is.EqualTo(expected.Select(value => (double)value)));
            int marked = discardOldest ? 0 : queueSize - 1;
            Assert.That(
                values.Select(value => value.StatusCode.Overflow),
                Is.EqualTo(Enumerable.Range(0, queueSize).Select(index => index == marked)));
        }

        /// <summary>
        /// The queue of an item is never larger than the server allows, whatever the provider passes on.
        /// </summary>
        [Test]
        public async Task QueueSizeOfAnItemFollowsTheLimitOfTheServerAsync()
        {
            uint limit = (uint)m_fixture.Config.ServerConfiguration!.MaxNotificationQueueSize;
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);

            StatusCode created = await client.MonitorAsync(provider.Sensor, uint.MaxValue).ConfigureAwait(false);
            Assert.That(created, Is.EqualTo(StatusCodes.Good));
            Assert.That(client.RevisedQueueSize, Is.EqualTo(limit));

            Assert.That(await client.ModifyAsync(5).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Assert.That(client.RevisedQueueSize, Is.EqualTo(5));
            Assert.That(await client.ModifyAsync(uint.MaxValue).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Assert.That(client.RevisedQueueSize, Is.EqualTo(limit));
        }

        /// <summary>
        /// The items apply the filter of the client, also when it changes, although the provider
        /// does nothing for it. A deadband in percent refers to the EURange property of the node.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ItemsApplyTheFilterOfTheClientAsync(bool percent, bool modified)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 0.0;
            provider.EURange = new Range { Low = 0, High = 200 };
            // 20 units both ways.
            var filter = new ExtensionObject(new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)(percent ? DeadbandType.Percent : DeadbandType.Absolute),
                DeadbandValue = percent ? 10 : 20
            });
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                StatusCode created = await client.MonitorAsync(provider.Sensor, filter: modified ? default : filter)
                    .ConfigureAwait(false);
                Assert.That(created, Is.EqualTo(StatusCodes.Good));
                if (modified)
                {
                    Assert.That(await client.ModifyAsync(10, filter).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
                }
                await client.PublishAsync(1).ConfigureAwait(false);

                provider.Push(15.0);
                provider.Push(25.0);
                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values.Select(Value), Is.EqualTo(s_overDeadband));
            }
            finally
            {
                provider.EURange = null;
            }
        }

        /// <summary>
        /// A deadband applies to every numeric DataType, also to one of a provider, which the type tree of
        /// the server does not know. It is refused for any other type.
        /// </summary>
        [Test]
        public async Task DeadbandAppliesToTheNumericTypesOfAProviderAsync([Values] bool percent, [Values] bool modified)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 0.0;
            provider.EURange = new Range { Low = 0, High = 200 };
            var filter = new ExtensionObject(new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)(percent ? DeadbandType.Percent : DeadbandType.Absolute),
                DeadbandValue = percent ? 10 : 20
            });
            try
            {
                foreach (string typeName in new[] { "Measurement", "Temperature", "Label", "Circular", "Unknown" })
                {
                    NodeId dataType = m_server.RawProvider.Id(typeName);
                    Assert.That(m_server.CurrentInstance.TypeTree.IsKnown(dataType), Is.False);
                    provider.Overlay = metadata => metadata.DataType = dataType;
                    await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                    StatusCode status = await client
                        .MonitorAsync(provider.Sensor, filter: modified ? default : filter).ConfigureAwait(false);
                    if (modified)
                    {
                        Assert.That(status, Is.EqualTo(StatusCodes.Good));
                        status = await client.ModifyAsync(10, filter).ConfigureAwait(false);
                    }
                    if (typeName is not ("Measurement" or "Temperature"))
                    {
                        Assert.That(status, Is.EqualTo(StatusCodes.BadFilterNotAllowed), typeName);
                        continue;
                    }
                    Assert.That(status, Is.EqualTo(StatusCodes.Good), typeName);
                    await client.PublishAsync(1).ConfigureAwait(false);
                    provider.Push(15.0);
                    provider.Push(25.0);
                    List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                    Assert.That(values.Select(Value), Is.EqualTo(s_overDeadband));
                }
            }
            finally
            {
                provider.Overlay = null;
                provider.EURange = null;
            }
        }

        /// <summary>
        /// A deadband in percent would reveal the EURange to a user who may not read it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DeadbandNeedsAnEURangeTheUserMayReadAsync(bool modified)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.EURange = new Range { Low = 0, High = 200 };
            ExtensionObject filter = PercentDeadband();
            Action<NodeMetadata>[] denials =
            [
                metadata => metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions,
                metadata => metadata.AccessLevel = AccessLevels.CurrentWrite,
                metadata => metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired
            ];
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                if (modified)
                {
                    await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
                }
                foreach (Action<NodeMetadata> denial in denials)
                {
                    provider.RangeOverlay = denial;
                    Assert.That(await RequestAsync().ConfigureAwait(false), Is.EqualTo(StatusCodes.BadDeadbandFilterInvalid));
                }
                provider.RangeOverlay = null;
                Assert.That(await RequestAsync().ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));

                Task<StatusCode> RequestAsync()
                {
                    return modified ? client.ModifyAsync(10, filter) : client.MonitorAsync(provider.Sensor, filter: filter);
                }
            }
            finally
            {
                provider.RangeOverlay = null;
                provider.EURange = null;
            }
        }

        /// <summary>
        /// The deadband refers to the EURange a client reads, also when another node manager
        /// replaces the property.
        /// </summary>
        [Test]
        public async Task DeadbandUsesTheReplacementOfTheEURangeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 0.0;
            provider.EURange = new Range { Low = 0, High = 1000 };
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new ReplacingFactory(
                        provider.RangeId,
                        nodeId => new PropertyState(null)
                        {
                            NodeId = nodeId,
                            BrowseName = QualifiedName.From(BrowseNames.EURange),
                            DisplayName = LocalizedText.From(BrowseNames.EURange),
                            TypeDefinitionId = VariableTypeIds.PropertyType,
                            DataType = DataTypeIds.Range,
                            ValueRank = ValueRanks.Scalar,
                            AccessLevel = AccessLevels.CurrentRead,
                            UserAccessLevel = AccessLevels.CurrentRead,
                            Value = Variant.FromStructure(new Range { Low = 0, High = 200 })
                        },
                        PushingNodeProvider.NamespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                Assert.That(
                    await client.MonitorAsync(provider.Sensor, filter: PercentDeadband()).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                await client.PublishAsync(1).ConfigureAwait(false);

                provider.Push(15.0);
                provider.Push(25.0);
                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values.Select(Value), Is.EqualTo(s_overDeadband));
            }
            finally
            {
                provider.EURange = null;
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// An item keeps the EURange of its filter when the provider refuses the modification.
        /// </summary>
        [Test]
        public async Task RefusedModificationKeepsTheEURangeOfTheItemAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 0.0;
            provider.EURange = new Range { Low = 0, High = 200 };
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                await client.MonitorAsync(provider.Sensor, filter: PercentDeadband()).ConfigureAwait(false);
                await client.PublishAsync(1).ConfigureAwait(false);

                provider.EURange = new Range { Low = 0, High = 2000 };
                provider.ModifyError = StatusCodes.BadTooManyOperations;
                Assert.That(
                    await client.ModifyAsync(10, PercentDeadband()).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadTooManyOperations));

                provider.Push(15.0);
                provider.Push(25.0);
                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values.Select(Value), Is.EqualTo(s_overDeadband));

                provider.ModifyError = null;
                Assert.That(
                    await client.ModifyAsync(10, PercentDeadband()).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                provider.Push(200.0);
                provider.Push(250.0);
                values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values.Select(Value), Is.EqualTo(s_overNewDeadband));
            }
            finally
            {
                provider.ModifyError = null;
                provider.EURange = null;
            }
        }

        /// <summary>
        /// Two modifications of one item that overlap keep the EURange each was validated with: the
        /// one that is applied last decides.
        /// </summary>
        [Test]
        public async Task OverlappingModificationsKeepTheirOwnEURangeAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 0.0;
            var firstArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondApplied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
                await client.PublishAsync(1).ConfigureAwait(false);

                provider.EURange = new Range { Low = 0, High = 200 };
                provider.BeforeModify = () =>
                {
                    provider.BeforeModify = null;
                    firstArrived.SetResult(true);
                    return secondApplied.Task;
                };
                Task<StatusCode> first = client.ModifyAsync(10, PercentDeadband());
                await firstArrived.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                provider.EURange = new Range { Low = 0, High = 2000 };
                StatusCode second = await client.ModifyAsync(10, PercentDeadband())
                    .WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                secondApplied.SetResult(true);

                Assert.That(second, Is.EqualTo(StatusCodes.Good));
                Assert.That(await first.ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
                provider.Push(15.0);
                provider.Push(25.0);
                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values.Select(Value), Is.EqualTo(s_overDeadband));
            }
            finally
            {
                secondApplied.TrySetResult(true);
                provider.BeforeModify = null;
                provider.EURange = null;
            }
        }

        /// <summary>
        /// A provider cannot drop or replace the filter the client asked for: a modification without
        /// the modifier of the request fails and changes nothing.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ModificationWithoutTheModifierIsRefusedAsync(bool modifiesTheItem)
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 0.0;
            var filter = new ExtensionObject(new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)DeadbandType.Absolute,
                DeadbandValue = 20
            });
            ServiceResult? modified = null;
            provider.ModifyOverride = (item, operation) =>
            {
                if (modifiesTheItem)
                {
                    modified = item.ModifyAttributes(
                        DiagnosticsMasks.None, TimestampsToReturn.Both, 1, null!, null!, null!, 0, 5, true);
                }
                operation.SetError(ServiceResult.Good);
            };
            try
            {
                await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
                await client.MonitorAsync(provider.Sensor, filter: filter).ConfigureAwait(false);
                await client.PublishAsync(1).ConfigureAwait(false);

                Assert.That(
                    await client.ModifyAsync(5).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadNotSupported));
                Assert.That(
                    modified?.StatusCode, Is.EqualTo(modifiesTheItem ? (StatusCode)StatusCodes.BadNotSupported : null));

                provider.Push(15.0);
                provider.Push(25.0);
                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values.Select(Value), Is.EqualTo(s_overDeadband));
            }
            finally
            {
                provider.ModifyOverride = null;
            }
        }

        /// <summary>
        /// A Variable has no Executable attribute, so no item is created for it.
        /// </summary>
        [Test]
        public async Task ItemOnAnAttributeTheNodeDoesNotHaveIsRefusedAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            Assert.That(
                await client.MonitorAsync(provider.Sensor, attributeId: Attributes.Executable).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadAttributeIdInvalid));
        }

        /// <summary>
        /// A filter that is not valid for the node, or that the host cannot apply, is refused.
        /// </summary>
        [Test]
        public async Task FiltersThatCannotBeAppliedAreRefusedAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            ExtensionObject percent = PercentDeadband();
            var absolute = new ExtensionObject(new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)DeadbandType.Absolute,
                DeadbandValue = 10
            });
            var aggregate = new ExtensionObject(new AggregateFilter
            {
                AggregateType = ObjectIds.AggregateFunction_Average,
                ProcessingInterval = 1000,
                StartTime = DateTimeUtc.Now
            });
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);

            // the node has no EURange.
            Assert.That(
                await client.MonitorAsync(provider.Sensor, filter: percent).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadDeadbandFilterInvalid));
            Assert.That(
                await client.MonitorAsync(provider.Sensor, attributeId: Attributes.DisplayName, filter: absolute)
                    .ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadFilterNotAllowed));
            Assert.That(
                await client.MonitorAsync(provider.Sensor, filter: aggregate).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));

            Assert.That(
                await client.MonitorAsync(provider.Sensor).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Assert.That(
                await client.ModifyAsync(10, percent).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadDeadbandFilterInvalid));
            Assert.That(
                await client.ModifyAsync(10, aggregate).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));
        }

        private static ExtensionObject PercentDeadband()
        {
            return new ExtensionObject(new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)DeadbandType.Percent,
                DeadbandValue = 10
            });
        }

        /// <summary>
        /// Holds back the checks of the provider's items until the result is disposed, which waits
        /// for the checks, so the next Publish finds every value.
        /// </summary>
        private static Gate HoldBackMetadata(PushingNodeProvider provider)
        {
            return new Gate(provider);
        }

        private sealed class Gate : IDisposable
        {
            public Gate(PushingNodeProvider provider)
            {
                m_provider = provider;
                provider.MetadataGate = m_open.Task;
            }

            public void Dispose()
            {
                m_provider.MetadataGate = null;
                m_open.SetResult(true);
                Assert.That(
                    SpinWait.SpinUntil(() => !m_provider.IsCheckingDelivery, TimeSpan.FromSeconds(30)), Is.True);
            }

            private readonly PushingNodeProvider m_provider;
            private readonly TaskCompletionSource<bool> m_open =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static double Value(DataValue value)
        {
            Assert.That(value.WrappedValue.TryGetValue(out double number), Is.True, value.StatusCode.ToString());
            return number;
        }

        /// <summary>
        /// A session with a subscription that publishes fast.
        /// </summary>
        private sealed class PublishingClient : IAsyncDisposable
        {
            private PublishingClient(
                ProviderTierTestServer server, RequestHeader header, SecureChannelContext channel, uint subscriptionId)
            {
                m_server = server;
                m_header = header;
                m_channel = channel;
                m_subscriptionId = subscriptionId;
            }

            /// <summary>The queue size the server returned last.</summary>
            public uint RevisedQueueSize { get; private set; }

            public ISession Session => m_server.CurrentInstance.SessionManager
                .GetSession(m_header.AuthenticationToken)!;

            public static async Task<PublishingClient> StartAsync(ProviderTierTests test)
            {
                (RequestHeader header, SecureChannelContext channel) = await test.m_server
                    .CreateAndActivateSessionAsync(nameof(PublishingClient) + Guid.NewGuid().ToString("N"))
                    .ConfigureAwait(false);
                header.Timestamp = DateTimeUtc.Now;
                CreateSubscriptionResponse response = await test.m_server.CreateSubscriptionAsync(
                    channel, header, 50, 1000, 10, 0, true, 0, RequestLifetime.None).ConfigureAwait(false);
                return new PublishingClient(test.m_server, header, channel, response.SubscriptionId);
            }

            public async Task<StatusCode> MonitorAsync(
                NodeId nodeId,
                uint queueSize = 10,
                bool discardOldest = true,
                uint attributeId = Attributes.Value,
                ExtensionObject filter = default)
            {
                MonitoredItemCreateRequest request = Monitor(nodeId);
                request.ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = attributeId };
                request.RequestedParameters.QueueSize = queueSize;
                request.RequestedParameters.DiscardOldest = discardOldest;
                request.RequestedParameters.Filter = filter;
                m_header.Timestamp = DateTimeUtc.Now;
                CreateMonitoredItemsResponse items = await m_server.CreateMonitoredItemsAsync(
                    m_channel, m_header, m_subscriptionId, TimestampsToReturn.Both, [request], RequestLifetime.None)
                    .ConfigureAwait(false);
                m_monitoredItemId = items.Results[0].MonitoredItemId;
                RevisedQueueSize = items.Results[0].RevisedQueueSize;
                return items.Results[0].StatusCode;
            }

            public async Task<StatusCode> ModifyAsync(uint queueSize, ExtensionObject filter = default)
            {
                m_header.Timestamp = DateTimeUtc.Now;
                ModifyMonitoredItemsResponse response = await m_server.ModifyMonitoredItemsAsync(
                    m_channel,
                    m_header,
                    m_subscriptionId,
                    TimestampsToReturn.Both,
                    [
                        new MonitoredItemModifyRequest
                        {
                            MonitoredItemId = m_monitoredItemId,
                            RequestedParameters = new MonitoringParameters
                            {
                                QueueSize = queueSize,
                                DiscardOldest = true,
                                Filter = filter
                            }
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                RevisedQueueSize = response.Results[0].RevisedQueueSize;
                return response.Results[0].StatusCode;
            }

            public async Task SetModeAsync(MonitoringMode mode)
            {
                m_header.Timestamp = DateTimeUtc.Now;
                SetMonitoringModeResponse response = await m_server.SetMonitoringModeAsync(
                    m_channel, m_header, m_subscriptionId, mode, [m_monitoredItemId], RequestLifetime.None)
                    .ConfigureAwait(false);
                Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
            }

            public async Task DeleteAsync()
            {
                m_header.Timestamp = DateTimeUtc.Now;
                DeleteMonitoredItemsResponse response = await m_server.DeleteMonitoredItemsAsync(
                    m_channel, m_header, m_subscriptionId, [m_monitoredItemId], RequestLifetime.None)
                    .ConfigureAwait(false);
                Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
            }

            /// <summary>Publishes until the client received at least <paramref name="count"/> values.</summary>
            public async Task<List<DataValue>> PublishAsync(int count)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var values = new List<DataValue>();
                while (values.Count < count)
                {
                    m_header.Timestamp = DateTimeUtc.Now;
                    PublishResponse response = await m_server.PublishAsync(
                        m_channel, m_header, m_acknowledgements, new RequestLifetime(timeout.Token)).ConfigureAwait(false);
                    m_acknowledgements =
                    [
                        new SubscriptionAcknowledgement
                        {
                            SubscriptionId = m_subscriptionId,
                            SequenceNumber = response.NotificationMessage.SequenceNumber
                        }
                    ];
                    foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                    {
                        if (data.TryGetValue(out DataChangeNotification? change))
                        {
                            foreach (MonitoredItemNotification item in change.MonitoredItems)
                            {
                                values.Add(item.Value);
                            }
                        }
                    }
                }
                return values;
            }

            public async ValueTask DisposeAsync()
            {
                m_header.Timestamp = DateTimeUtc.Now;
                await m_server.CloseSessionAsync(m_channel, m_header, true, RequestLifetime.None).ConfigureAwait(false);
            }

            private readonly ProviderTierTestServer m_server;
            private readonly RequestHeader m_header;
            private readonly SecureChannelContext m_channel;
            private readonly uint m_subscriptionId;
            private uint m_monitoredItemId;
            private ArrayOf<SubscriptionAcknowledgement> m_acknowledgements = [];
        }

        private static readonly double[] s_waitingValues = [2.0, 3.0, 4.0, 5.0];
        private static readonly double[] s_enabledValues = [5.0];
        private static readonly double[] s_overDeadband = [25.0];
        private static readonly double[] s_overNewDeadband = [250.0];
    }
}
