// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ClientSession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Redundancy.Server.Tests.Compliance
{
    /// <summary>
    /// Compliance tests (test suite 3335, CU "Redundancy Server") for non-transparent Server redundancy
    /// (OPC 10000-4 §6.6.2) against a RedundantServerSet of in-process reference servers.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Distributed")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class RedundancyServerComplianceTests
    {
        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            foreach (RedundantServerSet set in m_sets.Values)
            {
                await set.DisposeAsync().ConfigureAwait(false);
            }
            m_sets.Clear();
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Warm-000")]
        public Task WarmServerRedundancyObjectIsDefinedAsync()
        {
            return AssertServerRedundancyObjectAsync(RedundancySupport.Warm);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | HotAndMirrored-000")]
        public Task HotAndMirroredServerRedundancyObjectIsDefinedAsync()
        {
            return AssertServerRedundancyObjectAsync(RedundancySupport.HotAndMirrored);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Cold-000")]
        public Task ColdServerRedundancyObjectIsDefinedAsync()
        {
            return AssertServerRedundancyObjectAsync(RedundancySupport.Cold);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Hot-000")]
        public Task HotServerRedundancyObjectIsDefinedAsync()
        {
            return AssertServerRedundancyObjectAsync(RedundancySupport.Hot);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Warm-001")]
        public Task WarmServersHaveIdenticalAddressSpacesAsync()
        {
            return AssertIdenticalAddressSpacesAsync(RedundancySupport.Warm);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | HotAndMirrored-001")]
        public Task HotAndMirroredServersHaveIdenticalAddressSpacesAsync()
        {
            return AssertIdenticalAddressSpacesAsync(RedundancySupport.HotAndMirrored);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Hot-001")]
        public Task HotServersHaveIdenticalAddressSpacesAsync()
        {
            return AssertIdenticalAddressSpacesAsync(RedundancySupport.Hot);
        }

        /// <summary>
        /// The Cold backup is not running; once it is started its AddressSpace equals the active Server's.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server | Cold-001")]
        public async Task ColdBackupStartedLaterHasIdenticalAddressSpaceAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            await using RedundantServerSet set = await RedundantServerSet
                .StartAsync(RedundancySupport.Cold, ct, startBackups: false).ConfigureAwait(false);
            Assert.That(set.Backup.IsRunning, Is.False);

            SortedSet<string> primary;
            ArrayOf<string> primaryNamespaces;
            await using (ClientSession session = await set.ConnectAsync(set.Primary, ct).ConfigureAwait(false))
            {
                primary = await RedundancyComplianceHelpers.BrowseAddressSpaceAsync(session, ct).ConfigureAwait(false);
                primaryNamespaces = await ReadNamespacesAsync(session, ct).ConfigureAwait(false);
                await session.CloseAsync(ct).ConfigureAwait(false);
            }

            await set.StartMemberAsync(set.Backup, ct).ConfigureAwait(false);
            await using (ClientSession session = await set.ConnectAsync(set.Backup, ct).ConfigureAwait(false))
            {
                SortedSet<string> backup = await RedundancyComplianceHelpers.BrowseAddressSpaceAsync(session, ct)
                    .ConfigureAwait(false);
                ArrayOf<string> backupNamespaces = await ReadNamespacesAsync(session, ct).ConfigureAwait(false);
                AssertSameAddressSpace(primary, primaryNamespaces, backup, backupNamespaces);
                await session.CloseAsync(ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// One Server of the Warm set is active (healthy ServiceLevel); the backup reports a degraded level
        /// and both publish their own level in RedundantServerArray.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server | Warm-002")]
        public async Task WarmServiceLevelIdentifiesTheActiveServerAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(RedundancySupport.Warm, ct).ConfigureAwait(false);
            var levels = new Dictionary<RedundantSetMember, byte>();
            foreach (RedundantSetMember member in set.Members)
            {
                await using ClientSession session = await set.ConnectAsync(member, ct).ConfigureAwait(false);
                byte level = await RedundancyComplianceHelpers.ReadServiceLevelAsync(session, ct).ConfigureAwait(false);
                levels[member] = level;
                DataValue array = await RedundancyComplianceHelpers
                    .ReadValueAsync(session, VariableIds.Server_ServerRedundancy_RedundantServerArray, ct)
                    .ConfigureAwait(false);
                List<RedundantServerDataType> servers = RedundancyComplianceHelpers
                    .DecodeRedundantServerArray(array.WrappedValue);
                RedundantServerDataType? self = servers.Find(server => server.ServerId == member.ApplicationUri);
                Assert.That(self, Is.Not.Null, "RedundantServerArray lists the Server itself.");
                Assert.That(self!.ServerState, Is.EqualTo(ServerState.Running));
                await session.CloseAsync(ct).ConfigureAwait(false);
            }

            Assert.Multiple(() =>
            {
                Assert.That(levels[set.Primary], Is.InRange(ServiceLevels.HealthyMinimum, ServiceLevels.Maximum),
                    "The active Server reports a healthy ServiceLevel (200-255).");
                Assert.That(levels[set.Backup], Is.InRange((byte)(ServiceLevels.NoData + 1), ServiceLevels.DegradedMaximum),
                    "The Warm backup reports a degraded ServiceLevel (2-199) while it is not active.");
                Assert.That(levels.Values.Count(level => level >= ServiceLevels.HealthyMinimum), Is.EqualTo(1),
                    "Exactly one Server of the Warm set is active.");
            });
        }

        /// <summary>
        /// A Cold backup is not operating: a connection to it succeeds but it reports NoData.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server | Cold-002")]
        public async Task ColdBackupReportsNoDataAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(RedundancySupport.Cold, ct).ConfigureAwait(false);
            foreach (RedundantSetMember backup in set.Members.Skip(1))
            {
                await using ClientSession session = await set.ConnectAsync(backup, ct).ConfigureAwait(false);
                Assert.That(session.Connected, Is.True);
                Assert.That(await RedundancyComplianceHelpers.ReadServiceLevelAsync(session, ct).ConfigureAwait(false),
                    Is.EqualTo(ServiceLevels.NoData));
                DataValue support = await RedundancyComplianceHelpers
                    .ReadValueAsync(session, VariableIds.Server_ServerRedundancy_RedundancySupport, ct)
                    .ConfigureAwait(false);
                Assert.That(support.WrappedValue.GetInt32(), Is.EqualTo((int)RedundancySupport.Cold));
                await session.CloseAsync(ct).ConfigureAwait(false);
            }
            await using ClientSession active = await set.ConnectAsync(set.Primary, ct).ConfigureAwait(false);
            Assert.That(await RedundancyComplianceHelpers.ReadServiceLevelAsync(active, ct).ConfigureAwait(false),
                Is.GreaterThanOrEqualTo(ServiceLevels.HealthyMinimum));
            await active.CloseAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Every Server of the Hot set accepts a connection and reports a healthy ServiceLevel.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server | Hot-002")]
        public async Task HotServersAllAcceptConnectionsAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(RedundancySupport.Hot, ct).ConfigureAwait(false);
            foreach (RedundantSetMember member in set.Members)
            {
                await using ClientSession session = await set.ConnectAsync(member, ct).ConfigureAwait(false);
                Assert.That(session.Connected, Is.True);
                DataValue state = await RedundancyComplianceHelpers
                    .ReadValueAsync(session, VariableIds.Server_ServerStatus_State, ct).ConfigureAwait(false);
                Assert.That(state.WrappedValue.GetInt32(), Is.EqualTo((int)ServerState.Running));
                Assert.That(await RedundancyComplianceHelpers.ReadServiceLevelAsync(session, ct).ConfigureAwait(false),
                    Is.GreaterThanOrEqualTo(ServiceLevels.HealthyMinimum),
                    "All Servers of a Hot set are active.");
                await session.CloseAsync(ct).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Warm-003")]
        public Task WarmUserCanLoginOnEachServerAsync()
        {
            return AssertUserLoginOnEachServerAsync(RedundancySupport.Warm, checkRejected: false);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Hot-003")]
        public Task HotUserCanLoginOnEachServerAsync()
        {
            return AssertUserLoginOnEachServerAsync(RedundancySupport.Hot, checkRejected: false);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Cold-003")]
        public Task ColdAuthenticationIsConsistentOnEachServerAsync()
        {
            return AssertUserLoginOnEachServerAsync(RedundancySupport.Cold, checkRejected: true);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Warm-004")]
        public Task WarmUserAccessDeniedConsistentlyAsync()
        {
            return AssertAccessDeniedConsistentlyAsync(RedundancySupport.Warm);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | HotAndMirrored-009")]
        public Task HotAndMirroredUserAccessDeniedConsistentlyAsync()
        {
            return AssertAccessDeniedConsistentlyAsync(RedundancySupport.HotAndMirrored);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Cold-004")]
        public Task ColdUserAccessDeniedConsistentlyAsync()
        {
            return AssertAccessDeniedConsistentlyAsync(RedundancySupport.Cold);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Hot-004")]
        public Task HotUserAccessDeniedConsistentlyAsync()
        {
            return AssertAccessDeniedConsistentlyAsync(RedundancySupport.Hot);
        }

        /// <summary>
        /// Subscriptions exist on both Servers, publishing is enabled on the active Server only: only the active
        /// Server sends data changes until the backup's subscription is enabled (as on a failover).
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server | Warm-005")]
        public async Task WarmSubscriptionEnabledOnActiveServerOnlyAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(RedundancySupport.Warm, ct).ConfigureAwait(false);
            await using ClientSession active = await set.ConnectAsync(set.Primary, ct).ConfigureAwait(false);
            await using ClientSession backup = await set.ConnectAsync(set.Backup, ct).ConfigureAwait(false);
            Assert.That(await RedundancyComplianceHelpers.ReadServiceLevelAsync(active, ct).ConfigureAwait(false),
                Is.GreaterThan(await RedundancyComplianceHelpers.ReadServiceLevelAsync(backup, ct).ConfigureAwait(false)),
                "The Server connected first is the active one.");

            uint activeSubscription = await RedundancyComplianceHelpers
                .CreateClockSubscriptionAsync(active, true, ct).ConfigureAwait(false);
            uint backupSubscription = await RedundancyComplianceHelpers
                .CreateClockSubscriptionAsync(backup, false, ct).ConfigureAwait(false);

            (List<MonitoredItemNotification> activeChanges, _) = await RedundancyComplianceHelpers
                .PublishForAsync(active, activeSubscription, s_waitForData, ct, changes => changes.Count >= 2)
                .ConfigureAwait(false);
            (List<MonitoredItemNotification> backupChanges, int backupKeepAlives) = await RedundancyComplianceHelpers
                .PublishForAsync(backup, backupSubscription, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(activeChanges, Has.Count.GreaterThanOrEqualTo(2), "The active Server reports data changes.");
                Assert.That(backupChanges, Is.Empty, "The disabled backup subscription reports no data changes.");
                Assert.That(backupKeepAlives, Is.GreaterThan(0), "The backup subscription sends keep-alives.");
            });

            SetPublishingModeResponse enabled = await backup.SetPublishingModeAsync(
                null, true, [backupSubscription], ct).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(enabled.Results[0]), Is.True);
            (backupChanges, _) = await RedundancyComplianceHelpers
                .PublishForAsync(backup, backupSubscription, s_waitForData, ct, changes => changes.Count >= 1)
                .ConfigureAwait(false);
            Assert.That(backupChanges, Is.Not.Empty, "The enabled backup subscription reports data changes.");

            await RedundancyComplianceHelpers.DeleteSubscriptionAsync(active, activeSubscription, ct).ConfigureAwait(false);
            await RedundancyComplianceHelpers.DeleteSubscriptionAsync(backup, backupSubscription, ct).ConfigureAwait(false);
            await active.CloseAsync(ct).ConfigureAwait(false);
            await backup.CloseAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Subscriptions are enabled on both Servers: both report data changes.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server | Warm-006")]
        public async Task WarmSubscriptionEnabledOnBothServersAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(RedundancySupport.Warm, ct).ConfigureAwait(false);
            await using ClientSession active = await set.ConnectAsync(set.Primary, ct).ConfigureAwait(false);
            await using ClientSession backup = await set.ConnectAsync(set.Backup, ct).ConfigureAwait(false);

            uint activeSubscription = await RedundancyComplianceHelpers
                .CreateClockSubscriptionAsync(active, true, ct).ConfigureAwait(false);
            uint backupSubscription = await RedundancyComplianceHelpers
                .CreateClockSubscriptionAsync(backup, true, ct).ConfigureAwait(false);

            (List<MonitoredItemNotification> activeChanges, _) = await RedundancyComplianceHelpers
                .PublishForAsync(active, activeSubscription, s_waitForData, ct, changes => changes.Count >= 2)
                .ConfigureAwait(false);
            (List<MonitoredItemNotification> backupChanges, _) = await RedundancyComplianceHelpers
                .PublishForAsync(backup, backupSubscription, s_waitForData, ct, changes => changes.Count >= 2)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(activeChanges, Has.Count.GreaterThanOrEqualTo(2));
                Assert.That(backupChanges, Has.Count.GreaterThanOrEqualTo(2));
            });

            await RedundancyComplianceHelpers.DeleteSubscriptionAsync(active, activeSubscription, ct).ConfigureAwait(false);
            await RedundancyComplianceHelpers.DeleteSubscriptionAsync(backup, backupSubscription, ct).ConfigureAwait(false);
            await active.CloseAsync(ct).ConfigureAwait(false);
            await backup.CloseAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The client is connected to both Hot Servers with an active subscription on each; both report data
        /// changes, and when one Server fails the other keeps reporting.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server | Hot-005")]
        public async Task HotSubscriptionsOnBothServersSurviveFailureOfOneAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            await using RedundantServerSet set = await RedundantServerSet
                .StartAsync(RedundancySupport.Hot, ct).ConfigureAwait(false);
            ClientSession active = await set.ConnectAsync(set.Primary, ct).ConfigureAwait(false);
            await using ClientSession backup = await set.ConnectAsync(set.Backup, ct).ConfigureAwait(false);
            try
            {
                uint activeSubscription = await RedundancyComplianceHelpers
                    .CreateClockSubscriptionAsync(active, true, ct).ConfigureAwait(false);
                uint backupSubscription = await RedundancyComplianceHelpers
                    .CreateClockSubscriptionAsync(backup, true, ct).ConfigureAwait(false);
                (List<MonitoredItemNotification> activeChanges, _) = await RedundancyComplianceHelpers
                    .PublishForAsync(active, activeSubscription, s_waitForData, ct, changes => changes.Count >= 2)
                    .ConfigureAwait(false);
                (List<MonitoredItemNotification> backupChanges, _) = await RedundancyComplianceHelpers
                    .PublishForAsync(backup, backupSubscription, s_waitForData, ct, changes => changes.Count >= 2)
                    .ConfigureAwait(false);
                Assert.That(activeChanges, Has.Count.GreaterThanOrEqualTo(2));
                Assert.That(backupChanges, Has.Count.GreaterThanOrEqualTo(2));

                await set.Primary.StopAsync().ConfigureAwait(false);

                (backupChanges, _) = await RedundancyComplianceHelpers
                    .PublishForAsync(backup, backupSubscription, s_waitForData, ct, changes => changes.Count >= 2)
                    .ConfigureAwait(false);
                Assert.That(backupChanges, Has.Count.GreaterThanOrEqualTo(2),
                    "The remaining Hot Server keeps reporting data changes after the other Server failed.");
                Assert.That(await RedundancyComplianceHelpers.ReadServiceLevelAsync(backup, ct).ConfigureAwait(false),
                    Is.GreaterThanOrEqualTo(ServiceLevels.HealthyMinimum));
                await RedundancyComplianceHelpers.DeleteSubscriptionAsync(backup, backupSubscription, ct)
                    .ConfigureAwait(false);
                await backup.CloseAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                active.Dispose();
            }
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Warm-007")]
        public Task WarmFindServersReturnsTheRedundantSetAsync()
        {
            return AssertFindServersReturnsSetAsync(RedundancySupport.Warm);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | HotAndMirrored-010")]
        public Task HotAndMirroredFindServersReturnsTheRedundantSetAsync()
        {
            return AssertFindServersReturnsSetAsync(RedundancySupport.HotAndMirrored);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Cold-005")]
        public Task ColdFindServersReturnsTheRedundantSetAsync()
        {
            return AssertFindServersReturnsSetAsync(RedundancySupport.Cold);
        }

        [Test]
        [Property("Compliance", "Redundancy Server | Hot-006")]
        public Task HotFindServersReturnsTheRedundantSetAsync()
        {
            return AssertFindServersReturnsSetAsync(RedundancySupport.Hot);
        }

        private async Task AssertServerRedundancyObjectAsync(RedundancySupport mode)
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(mode, ct).ConfigureAwait(false);
            foreach (RedundantSetMember member in set.Members)
            {
                await using ClientSession session = await set.ConnectAsync(member, ct).ConfigureAwait(false);

                // ServerType -> ServerRedundancy component of type ServerRedundancyType.
                List<ReferenceDescription> serverTypeComponents = await RedundancyComplianceHelpers.BrowseAsync(
                    session, ObjectTypeIds.ServerType, ReferenceTypeIds.HasComponent, BrowseDirection.Forward, ct)
                    .ConfigureAwait(false);
                ReferenceDescription? declaration = serverTypeComponents.Find(
                    reference => reference.BrowseName == new QualifiedName(BrowseNames.ServerRedundancy));
                Assert.That(declaration, Is.Not.Null, "ServerType has a ServerRedundancy component.");
                Assert.That(declaration!.TypeDefinition.InnerNodeId, Is.EqualTo(ObjectTypeIds.ServerRedundancyType));

                // Server.ServerRedundancy is an instance of the subtype for non-transparent redundancy.
                List<ReferenceDescription> typeDefinition = await RedundancyComplianceHelpers.BrowseAsync(
                    session, ObjectIds.Server_ServerRedundancy, ReferenceTypeIds.HasTypeDefinition,
                    BrowseDirection.Forward, ct).ConfigureAwait(false);
                Assert.That(typeDefinition, Has.Count.EqualTo(1));
                Assert.That(typeDefinition[0].NodeId.InnerNodeId, Is.EqualTo(ObjectTypeIds.NonTransparentRedundancyType));
                List<ReferenceDescription> supertype = await RedundancyComplianceHelpers.BrowseAsync(
                    session, ObjectTypeIds.NonTransparentRedundancyType, ReferenceTypeIds.HasSubtype,
                    BrowseDirection.Inverse, ct).ConfigureAwait(false);
                Assert.That(supertype.Select(reference => reference.NodeId.InnerNodeId),
                    Is.EqualTo(new[] { ObjectTypeIds.ServerRedundancyType }));

                // Children: RedundancySupport and ServerUriArray, no Transparent CurrentServerId.
                List<ReferenceDescription> children = await RedundancyComplianceHelpers.BrowseAsync(
                    session, ObjectIds.Server_ServerRedundancy, ReferenceTypeIds.HasProperty, BrowseDirection.Forward, ct)
                    .ConfigureAwait(false);
                string[] childNames = [.. children.Select(child => child.BrowseName.Name ?? string.Empty)];
                Assert.That(childNames, Does.Contain(BrowseNames.RedundancySupport));
                Assert.That(childNames, Does.Contain(BrowseNames.ServerUriArray));
                Assert.That(childNames, Does.Not.Contain(BrowseNames.CurrentServerId));

                ReadResponse read = await session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    [
                        new ReadValueId
                        {
                            NodeId = VariableIds.Server_ServerRedundancy_RedundancySupport,
                            AttributeId = Attributes.Value
                        },
                        new ReadValueId
                        {
                            NodeId = VariableIds.Server_ServerRedundancy_ServerUriArray,
                            AttributeId = Attributes.Value
                        },
                        new ReadValueId
                        {
                            NodeId = VariableIds.Server_ServerRedundancy_ServerUriArray,
                            AttributeId = Attributes.DataType
                        },
                        new ReadValueId
                        {
                            NodeId = VariableIds.Server_ServerRedundancy_ServerUriArray,
                            AttributeId = Attributes.ValueRank
                        }
                    ],
                    ct).ConfigureAwait(false);
                Assert.That(read.Results.Count, Is.EqualTo(4));
                foreach (DataValue result in read.Results)
                {
                    Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                }
                Assert.That(read.Results[0].WrappedValue.GetInt32(), Is.EqualTo((int)mode));
                Assert.That(read.Results[1].WrappedValue.TryGetValue(out ArrayOf<string> serverUris), Is.True);
                Assert.That(serverUris.ToList(), Is.EquivalentTo(set.ServerUris),
                    "ServerUriArray lists every Server of the RedundantServerSet.");
                Assert.That(read.Results[2].WrappedValue.TryGetValue(out NodeId dataType), Is.True);
                Assert.That(dataType, Is.EqualTo(DataTypeIds.String));
                Assert.That(read.Results[3].WrappedValue.GetInt32(), Is.EqualTo(ValueRanks.OneDimension));
                await session.CloseAsync(ct).ConfigureAwait(false);
            }
        }

        private async Task AssertIdenticalAddressSpacesAsync(RedundancySupport mode)
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(mode, ct).ConfigureAwait(false);
            SortedSet<string>? expected = null;
            ArrayOf<string> expectedNamespaces = default;
            foreach (RedundantSetMember member in set.Members)
            {
                await using ClientSession session = await set.ConnectAsync(member, ct).ConfigureAwait(false);
                SortedSet<string> actual = await RedundancyComplianceHelpers.BrowseAddressSpaceAsync(session, ct)
                    .ConfigureAwait(false);
                ArrayOf<string> namespaces = await ReadNamespacesAsync(session, ct).ConfigureAwait(false);
                if (expected == null)
                {
                    Assert.That(actual, Has.Count.GreaterThan(100), "The AddressSpace was browsed.");
                    expected = actual;
                    expectedNamespaces = namespaces;
                }
                else
                {
                    AssertSameAddressSpace(expected, expectedNamespaces, actual, namespaces);
                }
                await session.CloseAsync(ct).ConfigureAwait(false);
            }
        }

        private async Task AssertUserLoginOnEachServerAsync(RedundancySupport mode, bool checkRejected)
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(mode, ct).ConfigureAwait(false);
            var rejections = new List<StatusCode>();
            foreach (RedundantSetMember member in set.Members)
            {
                await using ClientSession session = await set
                    .ConnectAsync(member, ct, new UserIdentity("user1", "password"u8)).ConfigureAwait(false);
                Assert.That(session.Connected, Is.True);
                Assert.That(session.Identity.TokenType, Is.EqualTo(UserTokenType.UserName));
                DataValue restricted = await RedundancyComplianceHelpers
                    .ReadValueAsync(session, RestrictedNodeId(session), ct).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(restricted.StatusCode), Is.True,
                    "The authenticated user has access on " + member.ApplicationUri);
                await session.CloseAsync(ct).ConfigureAwait(false);

                if (checkRejected)
                {
                    StatusCode rejection = StatusCodes.Good;
                    try
                    {
                        await using ClientSession rejected = await set
                            .ConnectAsync(member, ct, new UserIdentity("user1", "wrong-password"u8))
                            .ConfigureAwait(false);
                    }
                    catch (ServiceResultException ex)
                    {
                        rejection = ex.StatusCode;
                    }
                    rejections.Add(rejection);
                }
            }
            if (checkRejected)
            {
                Assert.That(rejections.Distinct().Count(), Is.EqualTo(1),
                    "Every Server rejects an invalid password with the same result: " + string.Join(", ", rejections));
                Assert.That(StatusCode.IsBad(rejections[0]), Is.True);
            }
        }

        private async Task AssertAccessDeniedConsistentlyAsync(RedundancySupport mode)
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(mode, ct).ConfigureAwait(false);
            var denied = new List<StatusCode>();
            foreach (RedundantSetMember member in set.Members)
            {
                await using ClientSession anonymous = await set.ConnectAsync(member, ct).ConfigureAwait(false);
                DataValue value = await RedundancyComplianceHelpers
                    .ReadValueAsync(anonymous, RestrictedNodeId(anonymous), ct).ConfigureAwait(false);
                denied.Add(value.StatusCode);
                await anonymous.CloseAsync(ct).ConfigureAwait(false);

                await using ClientSession user = await set
                    .ConnectAsync(member, ct, new UserIdentity("user1", "password"u8)).ConfigureAwait(false);
                DataValue allowed = await RedundancyComplianceHelpers
                    .ReadValueAsync(user, RestrictedNodeId(user), ct).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(allowed.StatusCode), Is.True, allowed.StatusCode.ToString());
                await user.CloseAsync(ct).ConfigureAwait(false);
            }
            Assert.That(denied[0], Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(denied, Is.All.EqualTo(denied[0]), "Access is denied the same way on every Server.");
        }

        private async Task AssertFindServersReturnsSetAsync(RedundancySupport mode)
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            RedundantServerSet set = await GetSetAsync(mode, ct).ConfigureAwait(false);
            foreach (RedundantSetMember member in set.Members)
            {
                ArrayOf<ApplicationDescription> servers = await set.FindServersAsync(member, ct).ConfigureAwait(false);
                List<ApplicationDescription> list = servers.ToList();
                Assert.That(list.Select(server => server.ApplicationUri), Is.EquivalentTo(set.ServerUris),
                    "FindServers on " + member.ApplicationUri + " returns every Server of the RedundantServerSet.");
                foreach (RedundantSetMember other in set.Members)
                {
                    ApplicationDescription description = list.Single(server => server.ApplicationUri == other.ApplicationUri);
                    Assert.That(description.ApplicationType, Is.EqualTo(ApplicationType.Server));
                    Assert.That(description.DiscoveryUrls.ToList(), Is.Not.Empty);
                    Assert.That(
                        description.DiscoveryUrls.ToList().Any(url =>
                            new Uri(url).Port == other.Port),
                        Is.True,
                        "The description of " + other.ApplicationUri + " carries its discovery URL.");
                }
            }
        }

        private static void AssertSameAddressSpace(
            SortedSet<string> expected,
            ArrayOf<string> expectedNamespaces,
            SortedSet<string> actual,
            ArrayOf<string> actualNamespaces)
        {
            // Index 1 is the Server's own ApplicationUri, which differs between the members.
            Assert.That(actualNamespaces.Count, Is.EqualTo(expectedNamespaces.Count));
            Assert.That(actualNamespaces[0], Is.EqualTo(expectedNamespaces[0]));
            Assert.That(actualNamespaces.ToList().Skip(2), Is.EqualTo(expectedNamespaces.ToList().Skip(2)));
            string[] missing = [.. expected.Except(actual).Take(10)];
            string[] extra = [.. actual.Except(expected).Take(10)];
            Assert.That(missing, Is.Empty, "References missing on the other Server.");
            Assert.That(extra, Is.Empty, "References only on the other Server.");
            Assert.That(actual, Has.Count.EqualTo(expected.Count));
        }

        private static async Task<ArrayOf<string>> ReadNamespacesAsync(ClientSession session, CancellationToken ct)
        {
            DataValue value = await RedundancyComplianceHelpers
                .ReadValueAsync(session, VariableIds.Server_NamespaceArray, ct).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<string> namespaces), Is.True);
            return namespaces;
        }

        private static NodeId RestrictedNodeId(ClientSession session)
        {
            int index = session.NamespaceUris.GetIndex(RedundancyComplianceHelpers.ReferenceServerNamespaceUri);
            Assert.That(index, Is.GreaterThan(0));
            return new NodeId("AccessRights_RolePermissions_AuthenticatedUser", (ushort)index);
        }

        private async Task<RedundantServerSet> GetSetAsync(RedundancySupport mode, CancellationToken ct)
        {
            if (!m_sets.TryGetValue(mode, out RedundantServerSet? set))
            {
                set = await RedundantServerSet.StartAsync(mode, ct).ConfigureAwait(false);
                m_sets[mode] = set;
            }
            return set;
        }

        private static readonly TimeSpan s_waitForData = TimeSpan.FromSeconds(10);
        private readonly Dictionary<RedundancySupport, RedundantServerSet> m_sets = [];
    }
}
