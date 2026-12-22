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
    /// Compliance tests (test suite 3335, CU "Redundancy Server Transparent") for transparent Server redundancy
    /// (OPC 10000-4 §6.6.2.3) against a set of two in-process reference servers that exchange their status
    /// through a shared store.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Distributed")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class RedundancyServerTransparentComplianceTests
    {
        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_set = await RedundantServerSet
                .StartAsync(RedundancySupport.Transparent, TestContext.CurrentContext.CancellationToken)
                .ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_set != null)
            {
                await m_set.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Server.ServerRedundancy is a TransparentRedundancyType with RedundancySupport Transparent,
        /// CurrentServerId and RedundantServerArray.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server Transparent | 000")]
        public async Task TransparentServerRedundancyObjectIsDefinedAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            await using ClientSession session = await m_set!.ConnectAsync(m_set.Primary, ct).ConfigureAwait(false);

            List<ReferenceDescription> serverTypeComponents = await RedundancyComplianceHelpers.BrowseAsync(
                session, ObjectTypeIds.ServerType, ReferenceTypeIds.HasComponent, BrowseDirection.Forward, ct)
                .ConfigureAwait(false);
            ReferenceDescription? declaration = serverTypeComponents.Find(
                reference => reference.BrowseName == new QualifiedName(BrowseNames.ServerRedundancy));
            Assert.That(declaration, Is.Not.Null);
            Assert.That(declaration!.TypeDefinition.InnerNodeId, Is.EqualTo(ObjectTypeIds.ServerRedundancyType));

            List<ReferenceDescription> typeDefinition = await RedundancyComplianceHelpers.BrowseAsync(
                session, ObjectIds.Server_ServerRedundancy, ReferenceTypeIds.HasTypeDefinition,
                BrowseDirection.Forward, ct).ConfigureAwait(false);
            Assert.That(typeDefinition, Has.Count.EqualTo(1));
            Assert.That(typeDefinition[0].NodeId.InnerNodeId, Is.EqualTo(ObjectTypeIds.TransparentRedundancyType));
            List<ReferenceDescription> supertype = await RedundancyComplianceHelpers.BrowseAsync(
                session, ObjectTypeIds.TransparentRedundancyType, ReferenceTypeIds.HasSubtype,
                BrowseDirection.Inverse, ct).ConfigureAwait(false);
            Assert.That(supertype.Select(reference => reference.NodeId.InnerNodeId),
                Is.EqualTo(new[] { ObjectTypeIds.ServerRedundancyType }));

            List<ReferenceDescription> children = await RedundancyComplianceHelpers.BrowseAsync(
                session, ObjectIds.Server_ServerRedundancy, ReferenceTypeIds.HasProperty, BrowseDirection.Forward, ct)
                .ConfigureAwait(false);
            string[] childNames = [.. children.Select(child => child.BrowseName.Name ?? string.Empty)];
            Assert.That(childNames, Does.Contain(BrowseNames.RedundancySupport));
            Assert.That(childNames, Does.Contain(BrowseNames.CurrentServerId));
            Assert.That(childNames, Does.Contain(BrowseNames.RedundantServerArray));
            Assert.That(childNames, Does.Not.Contain(BrowseNames.ServerUriArray));

            DataValue support = await RedundancyComplianceHelpers
                .ReadValueAsync(session, VariableIds.Server_ServerRedundancy_RedundancySupport, ct).ConfigureAwait(false);
            Assert.That(support.WrappedValue.GetInt32(), Is.EqualTo((int)RedundancySupport.Transparent));
            DataValue currentServerId = await RedundancyComplianceHelpers
                .ReadValueAsync(session, VariableIds.Server_ServerRedundancy_CurrentServerId, ct).ConfigureAwait(false);
            Assert.That(currentServerId.WrappedValue.TryGetValue(out string? id), Is.True);
            Assert.That(id, Is.EqualTo(m_set.Primary.CurrentServerId));
            DataValue array = await RedundancyComplianceHelpers
                .ReadValueAsync(session, VariableIds.Server_ServerRedundancy_RedundantServerArray, ct)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(array.StatusCode), Is.True);
            List<RedundantServerDataType> servers = RedundancyComplianceHelpers.DecodeRedundantServerArray(array.WrappedValue);
            Assert.That(servers.Select(server => server.ServerId),
                Is.EquivalentTo(m_set.Members.Select(member => member.CurrentServerId)),
                "RedundantServerArray lists every physical Server of the set.");
            Assert.That(servers.Select(server => server.ServerId), Does.Contain(id));
            await session.CloseAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// A subscription on the Server clock, CurrentServerId and RedundantServerArray receives continuous clock
        /// updates, the identifier of the serving Server and the ServiceLevel and state of every Server of the set.
        /// </summary>
        [Test]
        [Property("Compliance", "Redundancy Server Transparent | 001")]
        public async Task TransparentSubscriptionReportsClockCurrentServerIdAndServiceLevelsAsync()
        {
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            await using ClientSession session = await m_set!.ConnectAsync(m_set.Primary, ct).ConfigureAwait(false);
            uint subscriptionId = await RedundancyComplianceHelpers.CreateClockSubscriptionAsync(
                session,
                true,
                ct,
                VariableIds.Server_ServerRedundancy_CurrentServerId,
                VariableIds.Server_ServerRedundancy_RedundantServerArray).ConfigureAwait(false);
            string[] expectedIds = [.. m_set.Members.Select(member => member.CurrentServerId)];

            (List<MonitoredItemNotification> changes, _) = await RedundancyComplianceHelpers.PublishForAsync(
                session,
                subscriptionId,
                TimeSpan.FromSeconds(15),
                ct,
                received => received.Count(change => change.ClientHandle == 1) >= 3 &&
                    received.Any(change => change.ClientHandle == 2) &&
                    received.Any(change => change.ClientHandle == 3 && AllServersReported(change.Value, expectedIds)))
                .ConfigureAwait(false);

            MonitoredItemNotification[] clock = [.. changes.Where(change => change.ClientHandle == 1)];
            Assert.That(clock, Has.Length.GreaterThanOrEqualTo(3), "The Server clock is reported continuously.");
            Assert.That(clock.Select(change => change.Value.WrappedValue).Distinct().Count(), Is.EqualTo(clock.Length));
            int currentServerIdIndex = changes.FindIndex(change => change.ClientHandle == 2);
            Assert.That(currentServerIdIndex, Is.GreaterThanOrEqualTo(0), "CurrentServerId is reported.");
            Assert.That(changes[currentServerIdIndex].Value.WrappedValue.TryGetValue(out string? id), Is.True);
            Assert.That(id, Is.EqualTo(m_set.Primary.CurrentServerId));
            int arrayIndex = changes.FindLastIndex(change => change.ClientHandle == 3);
            Assert.That(arrayIndex, Is.GreaterThanOrEqualTo(0), "RedundantServerArray is reported.");
            Assert.That(AllServersReported(changes[arrayIndex].Value, expectedIds), Is.True,
                "RedundantServerArray reports the ServiceLevel and state of every Server of the set.");

            await RedundancyComplianceHelpers.DeleteSubscriptionAsync(session, subscriptionId, ct).ConfigureAwait(false);
            await session.CloseAsync(ct).ConfigureAwait(false);
        }

        private static bool AllServersReported(DataValue value, string[] expectedIds)
        {
            List<RedundantServerDataType> servers = RedundancyComplianceHelpers.DecodeRedundantServerArray(value.WrappedValue);
            return servers.Count == expectedIds.Length &&
                expectedIds.All(id => servers.Exists(server =>
                    server.ServerId == id &&
                    server.ServerState == ServerState.Running &&
                    server.ServiceLevel > ServiceLevels.NoData));
        }

        private RedundantServerSet? m_set;
    }
}
