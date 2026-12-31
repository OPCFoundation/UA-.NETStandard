// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry.Client;
using Opc.Ua.XRegistry.Server;
using Quickstarts.ReferenceServer;
using ISession = Opc.Ua.Client.ISession;
using UaDataTypeIds = Opc.Ua.DataTypeIds;
using UaReferenceTypeIds = Opc.Ua.ReferenceTypeIds;
using UaVariableTypeIds = Opc.Ua.VariableTypeIds;
using XRegistryMethodIds = Opc.Ua.XRegistry.MethodIds;
using XRegistryObjectTypeIds = Opc.Ua.XRegistry.ObjectTypeIds;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Exercises logical Resource and exact Version roles through an encrypted native session.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    [Category("RuntimeNodeSet")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class XRegistryRegistrarRolesIntegrationTests
    {
        /// <summary>
        /// An encrypted channel does not by itself authorize the anonymous user to register a group.
        /// </summary>
        [Test]
        public async Task NativeAnonymousRegistrationRequiresExplicitOptInAsync()
        {
            var native = new NativeFixture(allowAnonymousWrite: false);
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                RegistryTypeClient registry = native.Client.GetRegistry(native.Client.RegistryNodeId);
                await Assert.ThatAsync(
                    async () => await registry.CreateGroupAsync("schemas", ct).ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadUserAccessDenied)).ConfigureAwait(false);
            }
        }

        [TestCase("v7")]
        [TestCase("pump")]
        public async Task NativeCreateGetOrCreateAndDeletePreservesLogicalAndExactRolesAsync(string firstVersionId)
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                await AssertWireContractsAsync(native, ct).ConfigureAwait(false);

                RegistryTypeClient registry = native.Client.GetRegistry(native.Client.RegistryNodeId);
                NodeId groupId = await registry.CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                (NodeId existingGroupId, bool groupCreated) = await registry
                    .GetOrCreateGroupAsync("schemas", ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(groupId.IsNull, Is.False);
                    Assert.That(existingGroupId, Is.EqualTo(groupId));
                    Assert.That(groupCreated, Is.False);
                });

                GroupTypeClient group = native.Client.GetGroup(groupId);
                (NodeId firstId, string firstAssignedId, uint firstHandle) = await group
                    .CreateResourceAsync("pump", firstVersionId, false, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(firstId.IsNull, Is.False);
                    Assert.That(firstAssignedId, Is.EqualTo(firstVersionId));
                    Assert.That(firstHandle, Is.Zero);
                });

                ResourceRoles originalRoles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                AssertVersionSet(native, originalRoles, [(firstVersionId, firstId)]);
                ResourceSnapshot firstBefore = await ReadResourceSnapshotAsync(native, firstId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot initialLogical = await ReadResourceSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot earlierMeta = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                AssertResourceIdentity(firstBefore, firstVersionId, kLogicalXid + "/versions/" + firstVersionId);
                AssertResourceIdentity(initialLogical, firstVersionId, kLogicalXid);
                AssertDefaultProjection(initialLogical, firstBefore);
                Assert.Multiple(() =>
                {
                    Assert.That(earlierMeta.Epoch, Is.GreaterThan(0u));
                    Assert.That(earlierMeta.LabelsId, Is.Not.EqualTo(firstBefore.LabelsId));
                    Assert.That(earlierMeta.LabelsId, Is.Not.EqualTo(initialLogical.LabelsId));
                });

                (NodeId secondId, string secondAssignedId, uint secondHandle) = await group
                    .CreateResourceAsync("pump", "v8", false, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(secondId.IsNull, Is.False);
                    Assert.That(secondId, Is.Not.EqualTo(firstId));
                    Assert.That(secondAssignedId, Is.EqualTo("v8"));
                    Assert.That(secondHandle, Is.Zero);
                });

                ResourceSnapshot secondBefore = await ReadResourceSnapshotAsync(native, secondId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaAfterSelection = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(metaAfterSelection.Epoch, Is.GreaterThan(earlierMeta.Epoch));
                    Assert.That(metaAfterSelection.CreatedAt, Is.EqualTo(earlierMeta.CreatedAt));
                    Assert.That(metaAfterSelection.ModifiedAt, Is.GreaterThanOrEqualTo(earlierMeta.ModifiedAt));
                    Assert.That(metaAfterSelection.LabelsId, Is.EqualTo(earlierMeta.LabelsId));
                });

                var payload = ByteString.From(9, 8, 7, 6, 5);
                await CommitDocumentAsync(native.Client.GetResource(secondId), payload, ct).ConfigureAwait(false);
                ArrayOf<(string VersionId, NodeId NodeId)> bothVersions = [(firstVersionId, firstId), ("v8", secondId)];
                await AssertStableRolesAsync(native, groupId, originalRoles, bothVersions, ct).ConfigureAwait(false);
                ResourceSnapshot firstAfter = await ReadResourceSnapshotAsync(native, firstId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot secondAfter = await ReadResourceSnapshotAsync(native, secondId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot logicalAfter = await ReadResourceSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaAfterCommit = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                AssertResourceIdentity(firstAfter, firstVersionId, kLogicalXid + "/versions/" + firstVersionId);
                AssertResourceIdentity(secondAfter, "v8", kLogicalXid + "/versions/v8");
                AssertResourceIdentity(logicalAfter, "v8", kLogicalXid);
                AssertDefaultProjection(logicalAfter, secondAfter);
                Assert.Multiple(() =>
                {
                    Assert.That(firstAfter, Is.EqualTo(firstBefore));
                    Assert.That(secondAfter.Epoch, Is.GreaterThan(secondBefore.Epoch));
                    Assert.That(secondAfter.CreatedAt, Is.EqualTo(secondBefore.CreatedAt));
                    Assert.That(secondAfter.ModifiedAt, Is.GreaterThanOrEqualTo(secondBefore.ModifiedAt));
                    Assert.That(secondAfter.Size, Is.EqualTo((ulong)payload.Length));
                    Assert.That(secondAfter.LabelsId, Is.EqualTo(secondBefore.LabelsId));
                    Assert.That(secondAfter.LabelsId, Is.Not.EqualTo(firstAfter.LabelsId));
                    Assert.That(metaAfterCommit, Is.EqualTo(metaAfterSelection));
                    Assert.That(metaAfterCommit.LabelsId, Is.Not.EqualTo(secondAfter.LabelsId));
                    Assert.That(metaAfterCommit.LabelsId, Is.Not.EqualTo(logicalAfter.LabelsId));
                });
                await AssertNoVersionsComponentAsync(native, firstId, ct).ConfigureAwait(false);
                await AssertNoVersionsComponentAsync(native, secondId, ct).ConfigureAwait(false);
                await AssertEmptyLabelsAsync(native, firstAfter.LabelsId, ct).ConfigureAwait(false);
                await AssertEmptyLabelsAsync(native, secondAfter.LabelsId, ct).ConfigureAwait(false);
                await AssertEmptyLabelsAsync(native, logicalAfter.LabelsId, ct).ConfigureAwait(false);
                await AssertEmptyLabelsAsync(native, metaAfterCommit.LabelsId, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, originalRoles.LogicalId, payload, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, secondId, payload, ct).ConfigureAwait(false);

                (NodeId existingId, string existingVersionId, uint existingHandle, bool resourceCreated) = await group
                    .GetOrCreateResourceAsync("pump", firstVersionId, false, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(existingId, Is.EqualTo(firstId));
                    Assert.That(existingVersionId, Is.EqualTo(firstVersionId));
                    Assert.That(existingHandle, Is.Zero);
                    Assert.That(resourceCreated, Is.False);
                });
                await AssertStableRolesAsync(native, groupId, originalRoles, bothVersions, ct).ConfigureAwait(false);
                ResourceSnapshot firstAfterGet = await ReadResourceSnapshotAsync(native, firstId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot secondAfterGet = await ReadResourceSnapshotAsync(native, secondId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot logicalAfterGet = await ReadResourceSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaAfterGet = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(firstAfterGet, Is.EqualTo(firstAfter));
                    Assert.That(secondAfterGet, Is.EqualTo(secondAfter));
                    Assert.That(logicalAfterGet, Is.EqualTo(logicalAfter));
                    Assert.That(logicalAfterGet.VersionId, Is.EqualTo("v8"));
                    Assert.That(metaAfterGet, Is.EqualTo(metaAfterCommit));
                    Assert.That(firstAfterGet.Epoch, Is.GreaterThan(0u));
                    Assert.That(firstAfterGet.Epoch, Is.Not.EqualTo(metaAfterGet.Epoch));
                });
                await AssertDocumentAsync(native, originalRoles.LogicalId, payload, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, secondId, payload, ct).ConfigureAwait(false);

                await native.Client.GetResource(firstId).DeleteAsync(firstAfterGet.Epoch, ct).ConfigureAwait(false);
                await AssertAbsentAsync(native, [firstId], ct).ConfigureAwait(false);
                ArrayOf<(string VersionId, NodeId NodeId)> remainingVersions = [("v8", secondId)];
                await AssertStableRolesAsync(native, groupId, originalRoles, remainingVersions, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot logicalAfterDelete = await ReadResourceSnapshotAsync(
                    native,
                    originalRoles.LogicalId,
                    ct).ConfigureAwait(false);
                ResourceSnapshot remainingAfterDelete = await ReadResourceSnapshotAsync(native, secondId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaAfterDelete = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                AssertResourceIdentity(logicalAfterDelete, "v8", kLogicalXid);
                AssertDefaultProjection(logicalAfterDelete, remainingAfterDelete);
                Assert.Multiple(() =>
                {
                    Assert.That(remainingAfterDelete, Is.EqualTo(secondAfterGet));
                    Assert.That(metaAfterDelete.Epoch, Is.GreaterThan(metaAfterGet.Epoch));
                    Assert.That(metaAfterDelete.Epoch, Is.Not.EqualTo(earlierMeta.Epoch));
                    Assert.That(metaAfterDelete.CreatedAt, Is.EqualTo(earlierMeta.CreatedAt));
                    Assert.That(metaAfterDelete.LabelsId, Is.EqualTo(earlierMeta.LabelsId));
                    Assert.That(earlierMeta.Epoch, Is.GreaterThan(0u));
                });
                await AssertDocumentAsync(native, originalRoles.LogicalId, payload, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, secondId, payload, ct).ConfigureAwait(false);

                await Assert.ThatAsync(
                    async () => await native.Client.GetResource(originalRoles.LogicalId)
                        .DeleteAsync(earlierMeta.Epoch, ct)
                        .ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadInvalidState))
                    .ConfigureAwait(false);
                await AssertStableRolesAsync(native, groupId, originalRoles, remainingVersions, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot logicalAfterStale = await ReadResourceSnapshotAsync(
                    native,
                    originalRoles.LogicalId,
                    ct).ConfigureAwait(false);
                ResourceSnapshot remainingAfterStale = await ReadResourceSnapshotAsync(native, secondId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot currentMeta = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(logicalAfterStale, Is.EqualTo(logicalAfterDelete));
                    Assert.That(logicalAfterStale.VersionId, Is.EqualTo("v8"));
                    Assert.That(remainingAfterStale, Is.EqualTo(remainingAfterDelete));
                    Assert.That(currentMeta, Is.EqualTo(metaAfterDelete));
                    Assert.That(currentMeta.Epoch, Is.GreaterThan(0u));
                    Assert.That(remainingAfterStale.Epoch, Is.GreaterThan(0u));
                    Assert.That(currentMeta.Epoch, Is.Not.EqualTo(remainingAfterStale.Epoch));
                });
                await AssertDocumentAsync(native, originalRoles.LogicalId, payload, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, secondId, payload, ct).ConfigureAwait(false);

                await native.Client.GetResource(originalRoles.LogicalId)
                    .DeleteAsync(currentMeta.Epoch, ct)
                    .ConfigureAwait(false);
                ArrayOf<ReferenceDescription> groupChildren = await BrowseResourcesAsync(native, groupId, ct)
                    .ConfigureAwait(false);
                Assert.That(groupChildren, Is.Empty);
                await AssertAbsentAsync(native, [originalRoles.LogicalId, originalRoles.VersionsId, secondId], ct)
                    .ConfigureAwait(false);
            }
        }

        [Test]
        public async Task NativeAssignedVersionMatchesBrowseAndDuplicateCreateFailsAsync()
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);

                RegistryTypeClient registry = native.Client.GetRegistry(native.Client.RegistryNodeId);
                (NodeId groupId, bool groupCreated) = await registry
                    .GetOrCreateGroupAsync("schemas", ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(groupId.IsNull, Is.False);
                    Assert.That(groupCreated, Is.True);
                });
                GroupTypeClient group = native.Client.GetGroup(groupId);
                (NodeId exactId, string assignedId, uint handle, bool created) = await group
                    .GetOrCreateResourceAsync("pump", string.Empty, false, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(exactId.IsNull, Is.False);
                    Assert.That(assignedId, Is.Not.Null.And.Not.Empty);
                    Assert.That(handle, Is.Zero);
                    Assert.That(created, Is.True);
                });

                ResourceRoles originalRoles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                ArrayOf<(string VersionId, NodeId NodeId)> expectedVersions = [(assignedId, exactId)];
                AssertVersionSet(native, originalRoles, expectedVersions);
                ResourceSnapshot originalExact = await ReadResourceSnapshotAsync(native, exactId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot originalLogical = await ReadResourceSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot originalMeta = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                AssertResourceIdentity(originalExact, assignedId, kLogicalXid + "/versions/" + assignedId);
                AssertResourceIdentity(originalLogical, assignedId, kLogicalXid);
                AssertDefaultProjection(originalLogical, originalExact);
                await AssertNoVersionsComponentAsync(native, exactId, ct).ConfigureAwait(false);

                (NodeId repeatedId, string repeatedVersion, uint repeatedHandle, bool repeatedCreated) = await group
                    .GetOrCreateResourceAsync("pump", string.Empty, false, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(repeatedId, Is.EqualTo(exactId));
                    Assert.That(repeatedVersion, Is.EqualTo(assignedId));
                    Assert.That(repeatedHandle, Is.Zero);
                    Assert.That(repeatedCreated, Is.False);
                });
                await AssertStableRolesAsync(native, groupId, originalRoles, expectedVersions, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot repeatedExact = await ReadResourceSnapshotAsync(native, exactId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot repeatedLogical = await ReadResourceSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot repeatedMeta = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(repeatedExact, Is.EqualTo(originalExact));
                    Assert.That(repeatedLogical, Is.EqualTo(originalLogical));
                    Assert.That(repeatedLogical.VersionId, Is.EqualTo(assignedId));
                    Assert.That(repeatedMeta, Is.EqualTo(originalMeta));
                });

                await Assert.ThatAsync(
                    async () => await group.CreateResourceAsync("pump", assignedId, false, ct)
                        .ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadNodeIdExists))
                    .ConfigureAwait(false);
                await AssertStableRolesAsync(native, groupId, originalRoles, expectedVersions, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot afterDuplicateExact = await ReadResourceSnapshotAsync(native, exactId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot afterDuplicateLogical = await ReadResourceSnapshotAsync(
                    native,
                    originalRoles.LogicalId,
                    ct).ConfigureAwait(false);
                MetaSnapshot afterDuplicateMeta = await ReadMetaSnapshotAsync(native, originalRoles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(afterDuplicateExact, Is.EqualTo(originalExact));
                    Assert.That(afterDuplicateLogical, Is.EqualTo(originalLogical));
                    Assert.That(afterDuplicateLogical.VersionId, Is.EqualTo(assignedId));
                    Assert.That(afterDuplicateMeta, Is.EqualTo(originalMeta));
                });
            }
        }

        [Test]
        public async Task NativePinnedUnreadLogicalHandlePreservesVersionCursorAndSessionOwnershipAsync()
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                GroupTypeClient group = native.Client.GetGroup(groupId);
                (NodeId firstId, _, _) = await group.CreateResourceAsync("pump", "v1", false, ct)
                    .ConfigureAwait(false);
                await CommitDocumentAsync(native.Client.GetResource(firstId), ByteString.From(1, 2, 3, 4, 5), ct)
                    .ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                ResourceTypeClient logical = native.Client.GetResource(roles.LogicalId);
                uint oldHandle = await logical.OpenAsync(1, ct).ConfigureAwait(false);
                Assert.That(await logical.GetPositionAsync(oldHandle, ct).ConfigureAwait(false), Is.Zero);

                (NodeId secondId, _, _) = await group.CreateResourceAsync("pump", "v2", false, ct)
                    .ConfigureAwait(false);
                await CommitDocumentAsync(native.Client.GetResource(secondId), ByteString.From(9, 8, 7), ct)
                    .ConfigureAwait(false);
                ResourceSnapshot current = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.That(current.VersionId, Is.EqualTo("v2"));
                Assert.That(current.Size, Is.EqualTo(3uL));

                ISession peer = await native.CreateSessionAsync(ct).ConfigureAwait(false);
                await using (peer.ConfigureAwait(false))
                {
                    try
                    {
                        var peerClient = new GenericXRegistryClient(peer, native.Telemetry);
                        ResourceTypeClient peerLogical = peerClient.GetResource(roles.LogicalId);
                        await AssertServiceFailureAsync(
                            async () => await peerLogical.ReadAsync(oldHandle, 1, ct).ConfigureAwait(false),
                            StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
                        Assert.That(await logical.GetPositionAsync(oldHandle, ct).ConfigureAwait(false), Is.Zero);
                        await AssertServiceFailureAsync(
                            async () => await peerLogical.CloseAsync(oldHandle, ct).ConfigureAwait(false),
                            StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
                        Assert.That(await logical.GetPositionAsync(oldHandle, ct).ConfigureAwait(false), Is.Zero);

                        uint newHandle = await peerLogical.OpenAsync(1, ct).ConfigureAwait(false);
                        Assert.That(await peerLogical.GetPositionAsync(newHandle, ct).ConfigureAwait(false), Is.Zero);
                        await AssertReadAsync(logical, oldHandle, 2, ByteString.From(1, 2), 2, ct)
                            .ConfigureAwait(false);
                        await logical.SetPositionAsync(oldHandle, 1, ct).ConfigureAwait(false);
                        Assert.That(await logical.GetPositionAsync(oldHandle, ct).ConfigureAwait(false),
                            Is.EqualTo(1uL));
                        await AssertReadAsync(logical, oldHandle, 2, ByteString.From(2, 3), 3, ct)
                            .ConfigureAwait(false);
                        await AssertReadAsync(logical, oldHandle, 10, ByteString.From(4, 5), 5, ct)
                            .ConfigureAwait(false);
                        await AssertReadAsync(logical, oldHandle, 1, ByteString.Empty, 5, ct).ConfigureAwait(false);
                        await logical.SetPositionAsync(oldHandle, 99, ct).ConfigureAwait(false);
                        Assert.That(await logical.GetPositionAsync(oldHandle, ct).ConfigureAwait(false),
                            Is.EqualTo(5uL));

                        await AssertReadAsync(peerLogical, newHandle, 1, ByteString.From("\t"u8.ToArray()), 1, ct)
                            .ConfigureAwait(false);
                        await peerLogical.SetPositionAsync(newHandle, 0, ct).ConfigureAwait(false);
                        Assert.That(await peerLogical.GetPositionAsync(newHandle, ct).ConfigureAwait(false), Is.Zero);
                        await AssertReadAsync(peerLogical, newHandle, 2, ByteString.From(9, 8), 2, ct)
                            .ConfigureAwait(false);
                        await AssertReadAsync(peerLogical, newHandle, 10, ByteString.From(7), 3, ct)
                            .ConfigureAwait(false);
                        await AssertReadAsync(peerLogical, newHandle, 1, ByteString.Empty, 3, ct).ConfigureAwait(false);
                        await logical.CloseAsync(oldHandle, ct).ConfigureAwait(false);
                        await peerLogical.CloseAsync(newHandle, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        await CloseSessionAsync(peer).ConfigureAwait(false);
                    }
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task NativeLogicalAndExactAliasesShareVersionReservationsAsync(bool logicalReader)
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                GroupTypeClient group = native.Client.GetGroup(groupId);
                (NodeId firstId, _, _) = await group.CreateResourceAsync("pump", "v1", false, ct)
                    .ConfigureAwait(false);
                var firstBytes = ByteString.From(1, 2, 3, 4, 5);
                await CommitDocumentAsync(native.Client.GetResource(firstId), firstBytes, ct).ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                ResourceTypeClient reader = native.Client.GetResource(logicalReader ? roles.LogicalId : firstId);
                ResourceTypeClient opposite = native.Client.GetResource(logicalReader ? firstId : roles.LogicalId);
                uint handle = await reader.OpenAsync(1, ct).ConfigureAwait(false);
                await AssertServiceFailureAsync(
                    async () => await opposite.OpenAsync(2, ct).ConfigureAwait(false),
                    StatusCodes.BadNotWritable).ConfigureAwait(false);

                (NodeId secondId, _, _) = await group.CreateResourceAsync("pump", "v2", false, ct)
                    .ConfigureAwait(false);
                var secondBytes = ByteString.From(9, 8, 7);
                await CommitDocumentAsync(native.Client.GetResource(secondId), secondBytes, ct).ConfigureAwait(false);
                ResourceSnapshot current = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.That(current.VersionId, Is.EqualTo("v2"));
                await AssertDocumentAsync(native, roles.LogicalId, secondBytes, ct).ConfigureAwait(false);
                await AssertReadAsync(reader, handle, 10, firstBytes, 5, ct).ConfigureAwait(false);
                ResourceTypeClient exactFirst = native.Client.GetResource(firstId);
                await AssertServiceFailureAsync(
                    async () => await exactFirst.OpenAsync(2, ct).ConfigureAwait(false),
                    StatusCodes.BadNotWritable).ConfigureAwait(false);

                await reader.CloseAsync(handle, ct).ConfigureAwait(false);
                uint recovered = await exactFirst.OpenAsync(2, ct).ConfigureAwait(false);
                await exactFirst.CloseAsync(recovered, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, firstId, firstBytes, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, roles.LogicalId, secondBytes, ct).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task NativeSessionCloseDiscardsLogicalWriterAndReleasesReservationAsync()
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                (NodeId exactId, _, _) = await native.Client.GetGroup(groupId)
                    .CreateResourceAsync("pump", "v1", false, ct).ConfigureAwait(false);
                var originalBytes = ByteString.From(1, 2, 3, 4, 5);
                await CommitDocumentAsync(native.Client.GetResource(exactId), originalBytes, ct)
                    .ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                ResourceSnapshot exactBefore = await ReadResourceSnapshotAsync(native, exactId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot logicalBefore = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaBefore = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);

                ISession owner = await native.CreateSessionAsync(ct).ConfigureAwait(false);
                await using (owner.ConfigureAwait(false))
                {
                    try
                    {
                        var ownerClient = new GenericXRegistryClient(owner, native.Telemetry);
                        ResourceTypeClient ownerFile = ownerClient.GetResource(roles.LogicalId);
                        uint abandoned = await ownerFile.OpenAsync(2, ct).ConfigureAwait(false);
                        await ownerFile.WriteAsync(abandoned, ByteString.From(9, 8, 7), ct).ConfigureAwait(false);
                        await AssertServiceFailureAsync(
                            async () => await native.Client.GetResource(exactId).OpenAsync(2, ct)
                                .ConfigureAwait(false),
                            StatusCodes.BadNotWritable).ConfigureAwait(false);
                    }
                    finally
                    {
                        await CloseSessionAsync(owner).ConfigureAwait(false);
                    }
                }

                ResourceSnapshot exactAfter = await ReadResourceSnapshotAsync(native, exactId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot logicalAfter = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaAfter = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(exactAfter, Is.EqualTo(exactBefore));
                    Assert.That(logicalAfter, Is.EqualTo(logicalBefore));
                    Assert.That(metaAfter, Is.EqualTo(metaBefore));
                });
                await AssertDocumentAsync(native, exactId, originalBytes, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, roles.LogicalId, originalBytes, ct).ConfigureAwait(false);
                ResourceTypeClient file = native.Client.GetResource(exactId);
                uint recovered = await file.OpenAsync(2, ct).ConfigureAwait(false);
                await file.CloseAsync(recovered, ct).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task NativeIdenticalCloseAndAbandonedTransferPreserveExactBytesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                (NodeId exactId, _, _) = await native.Client.GetGroup(groupId)
                    .CreateResourceAsync("pump", "v1", false, ct).ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                MetaSnapshot meta = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false);
                var original = ByteString.From(4, 5, 6, 7);
                var events = new RegistryEvents(native);
                await using (events.ConfigureAwait(false))
                {
                    await events.StartAsync(ct).ConfigureAwait(false);
                    await CommitDocumentAsync(native.Client.GetResource(exactId), original, ct).ConfigureAwait(false);
                    ResourceSnapshot before = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    await events.ExpectDocumentUpdateAsync(exactId, roles.LogicalId, before, ct).ConfigureAwait(false);
                    await AssertDocumentAsync(native, exactId, original, ct).ConfigureAwait(false);
                    ResourceSnapshot rewritten;
                    ISession owner = await native.CreateSessionAsync(ct).ConfigureAwait(false);
                    await using (owner.ConfigureAwait(false))
                    {
                        try
                        {
                            var ownerClient = new GenericXRegistryClient(owner, native.Telemetry);
                            ResourceTypeClient file = ownerClient.GetResource(exactId);
                            uint writer = await file.OpenAsync(6, ct).ConfigureAwait(false);
                            await file.WriteAsync(writer, original, ct).ConfigureAwait(false);
                            await events.ExpectAsync(ct).ConfigureAwait(false);
                            Assert.That(await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false),
                                Is.EqualTo(before));
                            DateTimeUtc start = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                            await file.CloseAsync(writer, ct).ConfigureAwait(false);
                            DateTimeUtc end = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                            rewritten = await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false);
                            Assert.That(rewritten.Epoch, Is.EqualTo(before.Epoch + 1));
                            Assert.That(rewritten.ModifiedAt, Is.InRange(start, end));
                            await events.ExpectDocumentUpdateAsync(exactId, roles.LogicalId, rewritten, ct)
                                .ConfigureAwait(false);
                            await AssertCommittedAsync(rewritten).ConfigureAwait(false);

                            uint abandoned = await file.OpenAsync(6, ct).ConfigureAwait(false);
                            await file.WriteAsync(abandoned, ByteString.From(9, 8), ct).ConfigureAwait(false);
                            await events.ExpectAsync(ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            await CloseSessionAsync(owner).ConfigureAwait(false);
                        }
                    }
                    await events.ExpectAsync(ct).ConfigureAwait(false);
                    await AssertCommittedAsync(rewritten).ConfigureAwait(false);
                }

                async Task AssertCommittedAsync(ResourceSnapshot expected)
                {
                    Assert.That(await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false),
                        Is.EqualTo(expected));
                    ResourceSnapshot logical = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(logical, expected);
                    Assert.That(logical.ModifiedAt, Is.EqualTo(expected.ModifiedAt));
                    Assert.That(await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false),
                        Is.EqualTo(meta));
                    await AssertDocumentAsync(native, exactId, original, ct).ConfigureAwait(false);
                    await AssertDocumentAsync(native, roles.LogicalId, original, ct).ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task NativeLogicalWriterCommitsItsPinnedVersionAfterDefaultChangesAsync()
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                GroupTypeClient group = native.Client.GetGroup(groupId);
                (NodeId firstId, _, _) = await group.CreateResourceAsync("pump", "v1", false, ct)
                    .ConfigureAwait(false);
                await CommitDocumentAsync(native.Client.GetResource(firstId), ByteString.From(1, 2, 3, 4), ct)
                    .ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                ResourceTypeClient logical = native.Client.GetResource(roles.LogicalId);
                ResourceSnapshot firstBefore = await ReadResourceSnapshotAsync(native, firstId, ct)
                    .ConfigureAwait(false);
                uint pinned = await logical.OpenAsync(6, ct).ConfigureAwait(false);
                (NodeId secondId, string assigned, uint secondHandle) = await group
                    .CreateResourceAsync("pump", "v2", true, ct).ConfigureAwait(false);
                Assert.That(assigned, Is.EqualTo("v2"));
                Assert.That(secondHandle, Is.Not.Zero);
                var secondBytes = ByteString.From(7, 8, 9);
                ResourceTypeClient second = native.Client.GetResource(secondId);
                await second.WriteAsync(secondHandle, secondBytes, ct).ConfigureAwait(false);
                await second.CloseAsync(secondHandle, ct).ConfigureAwait(false);
                ResourceSnapshot logicalBefore = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot secondBefore = await ReadResourceSnapshotAsync(native, secondId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaBefore = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);

                var firstBytes = ByteString.From(5, 4, 3, 2, 1);
                await logical.WriteAsync(pinned, firstBytes, ct).ConfigureAwait(false);
                await logical.CloseAsync(pinned, ct).ConfigureAwait(false);
                ResourceSnapshot firstAfter = await ReadResourceSnapshotAsync(native, firstId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot secondAfter = await ReadResourceSnapshotAsync(native, secondId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot logicalAfter = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaAfter = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(firstAfter.Epoch, Is.EqualTo(firstBefore.Epoch + 1));
                    Assert.That(firstAfter.Size, Is.EqualTo((ulong)firstBytes.Length));
                    Assert.That(firstAfter.Xid, Is.EqualTo(firstBefore.Xid));
                    Assert.That(secondAfter, Is.EqualTo(secondBefore));
                    Assert.That(logicalAfter, Is.EqualTo(logicalBefore));
                    Assert.That(logicalAfter.VersionId, Is.EqualTo("v2"));
                    Assert.That(metaAfter, Is.EqualTo(metaBefore));
                });
                await AssertDocumentAsync(native, firstId, firstBytes, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, secondId, secondBytes, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, roles.LogicalId, secondBytes, ct).ConfigureAwait(false);

                await second.DeleteAsync(secondAfter.Epoch, ct).ConfigureAwait(false);
                await AssertStableRolesAsync(native, groupId, roles, [("v1", firstId)], ct).ConfigureAwait(false);
                ResourceSnapshot restored = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot surviving = await ReadResourceSnapshotAsync(native, firstId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot afterDeletion = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(surviving, Is.EqualTo(firstAfter));
                    Assert.That(restored.VersionId, Is.EqualTo("v1"));
                    Assert.That(restored.Xid, Is.EqualTo(kLogicalXid));
                    Assert.That(afterDeletion.Epoch, Is.EqualTo(metaBefore.Epoch + 1));
                    Assert.That(afterDeletion.CreatedAt, Is.EqualTo(metaBefore.CreatedAt));
                });
                AssertDefaultProjection(restored, surviving);
                await AssertAbsentAsync(native, [secondId], ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, roles.LogicalId, firstBytes, ct).ConfigureAwait(false);
            }
        }

        [TestCase("Labels")]
        [TestCase("MetaLabels")]
        public async Task NativeUpdatesCorrelateCoalesceAndPreserveNoOpOwnedStateAsync(string labelsRole)
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                (NodeId exactId, _, _) = await native.Client.GetGroup(groupId)
                    .CreateResourceAsync("pump", "v1", false, ct).ConfigureAwait(false);
                await CommitDocumentAsync(native.Client.GetResource(exactId), ByteString.From(1, 2, 3, 4), ct)
                    .ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                ResourceTypeClient logical = native.Client.GetResource(roles.LogicalId);
                MetaSnapshot initialMeta = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                var updates = new NativeUpdates(native);
                await using (updates.ConfigureAwait(false))
                {
                    await updates.StartAsync(ct).ConfigureAwait(false);
                    await CommitChunksAsync(logical, ByteString.From(5, 6, 7, 8), ct).ConfigureAwait(false);
                    ResourceSnapshot first = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    await updates.WaitForPairAsync(first.Epoch, ct).ConfigureAwait(false);

                    var committed = ByteString.From(9, 10, 11, 12);
                    await CommitChunksAsync(logical, committed, ct).ConfigureAwait(false);
                    ResourceSnapshot second = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    await updates.WaitForPairAsync(second.Epoch, ct).ConfigureAwait(false);
                    Assert.That(second.Epoch, Is.EqualTo(first.Epoch + 1));
                    ResourceUpdatedEventTypeRecord resourceEvent = updates.ResourceUpdates.ToList()
                        .Single(evt => evt.Epoch == first.Epoch);
                    VersionUpdatedEventTypeRecord versionEvent = updates.VersionUpdates.ToList()
                        .Single(evt => evt.Epoch == first.Epoch);
                    Assert.Multiple(() =>
                    {
                        Assert.That(resourceEvent.EventType,
                            Is.EqualTo(native.LocalNodeId(XRegistryObjectTypeIds.ResourceUpdatedEventType)));
                        Assert.That(versionEvent.EventType,
                            Is.EqualTo(native.LocalNodeId(XRegistryObjectTypeIds.VersionUpdatedEventType)));
                        Assert.That(resourceEvent.SourceNode, Is.EqualTo(roles.LogicalId));
                        Assert.That(versionEvent.SourceNode, Is.EqualTo(exactId));
                        Assert.That(resourceEvent.Subject, Is.EqualTo(kLogicalXid));
                        Assert.That(versionEvent.Subject, Is.EqualTo(kLogicalXid + "/versions/v1"));
                        Assert.That(resourceEvent.SourceUrl, Is.EqualTo(kEventSourceUrl));
                        Assert.That(versionEvent.SourceUrl, Is.EqualTo(kEventSourceUrl));
                        Assert.That(resourceEvent.Epoch, Is.EqualTo(first.Epoch));
                        Assert.That(versionEvent.Epoch, Is.EqualTo(first.Epoch));
                        Assert.That(resourceEvent.MetaEpoch, Is.EqualTo(initialMeta.Epoch));
                        Assert.That(resourceEvent.Time, Is.EqualTo(versionEvent.Time));
                        Assert.That(resourceEvent.Time, Is.GreaterThan(DateTime.MinValue));
                        Assert.That(updates.ResourceUpdates.ToList().Select(evt => evt.Epoch),
                            Is.EqualTo([first.Epoch, second.Epoch]));
                        Assert.That(updates.VersionUpdates.ToList().Select(evt => evt.Epoch),
                            Is.EqualTo([first.Epoch, second.Epoch]));
                    });

                    await CommitChunksAsync(logical, committed, ct).ConfigureAwait(false);
                    ResourceSnapshot rewritten = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    Assert.That(rewritten.Epoch, Is.EqualTo(second.Epoch + 1));
                    await updates.WaitForPairAsync(rewritten.Epoch, ct).ConfigureAwait(false);
                    ResourceSnapshot logicalBefore = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(logicalBefore, rewritten);
                    MetaSnapshot metaBefore = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    Assert.That(metaBefore, Is.EqualTo(initialMeta));
                    uint untouched = await logical.OpenAsync(2, ct).ConfigureAwait(false);
                    await logical.WriteAsync(untouched, ByteString.Empty, ct).ConfigureAwait(false);
                    await logical.CloseAsync(untouched, ct).ConfigureAwait(false);
                    ResourceSnapshot exactNoOp = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot logicalNoOp = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaNoOp = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(exactNoOp, Is.EqualTo(rewritten));
                        Assert.That(logicalNoOp, Is.EqualTo(logicalBefore));
                        Assert.That(metaNoOp, Is.EqualTo(metaBefore));
                    });
                    await AssertDocumentAsync(native, roles.LogicalId, committed, ct).ConfigureAwait(false);

                    bool metaLabels = labelsRole == "MetaLabels";
                    NodeId labelsId = await ReadLabelsIdAsync(
                        native, metaLabels ? roles.LogicalId : exactId, labelsRole, ct).ConfigureAwait(false);
                    var labels = new AttributesTypeClient(native.Session, labelsId, native.Telemetry);
                    uint epoch = metaLabels ? metaBefore.Epoch : rewritten.Epoch;
                    await labels.AddAttributeAsync("owner", "plant-1", epoch, ct).ConfigureAwait(false);
                    ResourceSnapshot exactLabel = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot logicalLabel = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaLabel = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    if (metaLabels)
                    {
                        Assert.Multiple(() =>
                        {
                            Assert.That(exactLabel, Is.EqualTo(exactNoOp));
                            Assert.That(logicalLabel, Is.EqualTo(logicalNoOp));
                            Assert.That(metaLabel.Epoch, Is.EqualTo(metaBefore.Epoch + 1));
                        });
                    }
                    else
                    {
                        Assert.That(exactLabel.Epoch, Is.EqualTo(rewritten.Epoch + 1));
                        Assert.That(metaLabel, Is.EqualTo(metaBefore));
                        AssertDefaultProjection(logicalLabel, exactLabel);
                    }
                    ArrayOf<DataValue> labelValue = await native.ReadPropertiesAsync(
                        labelsId, [native.Name("owner")], ct).ConfigureAwait(false);
                    Assert.That(DecodeString(labelValue[0]), Is.EqualTo("plant-1"));
                    uint currentEpoch = metaLabels ? metaLabel.Epoch : exactLabel.Epoch;
                    await labels.AddAttributeAsync("owner", "plant-1", currentEpoch, ct).ConfigureAwait(false);
                    ResourceSnapshot repeatedExact = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot repeatedLogical = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot repeatedMeta = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    if (metaLabels)
                    {
                        Assert.That(repeatedMeta.Epoch, Is.EqualTo(currentEpoch + 1));
                        Assert.That(repeatedExact, Is.EqualTo(exactLabel));
                        Assert.That(repeatedLogical, Is.EqualTo(logicalLabel));
                    }
                    else
                    {
                        Assert.That(repeatedExact.Epoch, Is.EqualTo(currentEpoch + 1));
                        AssertDefaultProjection(repeatedLogical, repeatedExact);
                        Assert.That(repeatedMeta, Is.EqualTo(metaLabel));
                    }
                    await AssertServiceFailureAsync(
                        async () => await labels.RemoveAttributeAsync("absent", currentEpoch + 1, ct)
                            .ConfigureAwait(false),
                        StatusCodes.BadInvalidArgument).ConfigureAwait(false);
                    await AssertServiceFailureAsync(
                        async () => await labels.AddAttributeAsync("owner", "stale", currentEpoch, ct)
                            .ConfigureAwait(false),
                        StatusCodes.BadInvalidState).ConfigureAwait(false);

                    ResourceSnapshot exactAfter = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot logicalAfter = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaAfter = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    labelValue = await native.ReadPropertiesAsync(labelsId, [native.Name("owner")], ct)
                        .ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(exactAfter, Is.EqualTo(repeatedExact));
                        Assert.That(logicalAfter, Is.EqualTo(repeatedLogical));
                        Assert.That(metaAfter, Is.EqualTo(repeatedMeta));
                        Assert.That(DecodeString(labelValue[0]), Is.EqualTo("plant-1"));
                    });
                    await AssertDocumentAsync(native, exactId, committed, ct).ConfigureAwait(false);
                    await AssertDocumentAsync(native, roles.LogicalId, committed, ct).ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task NativeDefaultSwitchEventsDescribeDelegatedVersionAttributesAsync()
        {
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                GroupTypeClient group = native.Client.GetGroup(groupId);
                (NodeId firstId, _, _) = await group.CreateResourceAsync("pump", "v1", false, ct)
                    .ConfigureAwait(false);
                var document = ByteString.From(1, 2, 3, 4, 5);
                await CommitDocumentAsync(native.Client.GetResource(firstId), document, ct).ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                NodeId labelsId = await ReadLabelsIdAsync(native, firstId, "Labels", ct).ConfigureAwait(false);
                var labels = new AttributesTypeClient(native.Session, labelsId, native.Telemetry);
                await labels.AddAttributeAsync("owner", "old-default", 0, ct).ConfigureAwait(false);
                ResourceSnapshot first = await ReadResourceSnapshotAsync(native, firstId, ct).ConfigureAwait(false);
                ResourceSnapshot logicalBefore = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                MetaSnapshot metaBefore = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                ArrayOf<DataValue> originalFormat = await native.ReadPropertiesAsync(
                    roles.LogicalId, [native.Name("Format"), native.Name("ContentType")], ct).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(first.Epoch, Is.EqualTo(3u));
                    Assert.That(first.Size, Is.EqualTo(5ul));
                    Assert.That(logicalBefore.VersionId, Is.EqualTo("v1"));
                    Assert.That(metaBefore.Epoch, Is.EqualTo(1u));
                    Assert.That(DecodeString(originalFormat[0]), Is.EqualTo("avro"));
                    Assert.That(DecodeString(originalFormat[1]), Is.Null);
                });
                foreach (NodeId id in new[] { first.LabelsId, logicalBefore.LabelsId })
                {
                    ArrayOf<DataValue> values = await native.ReadPropertiesAsync(id, [native.Name("owner")], ct)
                        .ConfigureAwait(false);
                    Assert.That(DecodeString(values[0]), Is.EqualTo("old-default"));
                }

                var updates = new NativeUpdates(native);
                await using (updates.ConfigureAwait(false))
                {
                    await updates.StartAsync(ct).ConfigureAwait(false);
                    (NodeId secondId, _, _) = await group.CreateResourceAsync("pump", "v2", false, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot second = await ReadResourceSnapshotAsync(native, secondId, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot logicalSelected = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaSelected = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(logicalSelected, second);
                    Assert.Multiple(() =>
                    {
                        Assert.That(second.VersionId, Is.EqualTo("v2"));
                        Assert.That(second.Epoch, Is.EqualTo(1u));
                        Assert.That(second.Size, Is.Zero);
                        Assert.That(logicalSelected.LabelsId, Is.EqualTo(logicalBefore.LabelsId));
                        Assert.That(metaSelected.Epoch, Is.EqualTo(metaBefore.Epoch + 1));
                        Assert.That(metaSelected.CreatedAt, Is.EqualTo(metaBefore.CreatedAt));
                        Assert.That(metaSelected.LabelsId, Is.EqualTo(metaBefore.LabelsId));
                    });
                    await AssertEmptyLabelsAsync(native, logicalSelected.LabelsId, ct).ConfigureAwait(false);
                    ArrayOf<DataValue> selectedFormat = await native.ReadPropertiesAsync(
                        roles.LogicalId, [native.Name("Format"), native.Name("ContentType")], ct).ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(DecodeString(selectedFormat[0]), Is.Null);
                        Assert.That(DecodeString(selectedFormat[1]), Is.Null);
                    });
                    ResourceUpdatedEventTypeRecord creation = await updates.WaitForResourceAsync(
                        roles.LogicalId, second.Epoch, ct).ConfigureAwait(false);
                    (NodeId selectedId, string assignedId, uint handle, bool created) = await group
                        .GetOrCreateResourceAsync("pump", string.Empty, false, ct).ConfigureAwait(false);
                    MetaSnapshot metaAfterLookup = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(selectedId, Is.EqualTo(secondId));
                        Assert.That(assignedId, Is.EqualTo("v2"));
                        Assert.That(handle, Is.Zero);
                        Assert.That(created, Is.False);
                        Assert.That(metaAfterLookup, Is.EqualTo(metaSelected));
                    });

                    await native.Client.GetResource(secondId).DeleteAsync(second.Epoch, ct).ConfigureAwait(false);
                    ResourceUpdatedEventTypeRecord deletion = await updates.WaitForResourceAsync(
                        roles.LogicalId, first.Epoch, ct).ConfigureAwait(false);
                    ResourceSnapshot survivor = await ReadResourceSnapshotAsync(native, firstId, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot logicalRestored = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaRestored = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(logicalRestored, first);
                    ArrayOf<DataValue> restoredLabel = await native.ReadPropertiesAsync(
                        logicalRestored.LabelsId, [native.Name("owner")], ct).ConfigureAwait(false);
                    ArrayOf<DataValue> restoredFormat = await native.ReadPropertiesAsync(
                        roles.LogicalId, [native.Name("Format")], ct).ConfigureAwait(false);
                    await AssertDocumentAsync(native, roles.LogicalId, document, ct).ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(survivor, Is.EqualTo(first));
                        Assert.That(DecodeString(restoredLabel[0]), Is.EqualTo("old-default"));
                        Assert.That(DecodeString(restoredFormat[0]), Is.EqualTo("avro"));
                        Assert.That(metaRestored.Epoch, Is.EqualTo(metaBefore.Epoch + 2));
                        Assert.That(metaRestored.CreatedAt, Is.EqualTo(metaBefore.CreatedAt));
                        Assert.That(metaRestored.LabelsId, Is.EqualTo(metaBefore.LabelsId));
                        Assert.That(updates.ResourceUpdates.Count, Is.EqualTo(2),
                            "Default deletion is an ordered barrier after the no-op lookup.");
                        Assert.That(updates.VersionUpdates, Is.Empty);
                        Assert.That(updates.ResourceUpdates.ToList().Select(evt => evt.MetaEpoch),
                            Is.EqualTo([metaBefore.Epoch + 1, metaBefore.Epoch + 2]));
                        Assert.That(creation.Epoch, Is.EqualTo(1u));
                        Assert.That(deletion.Epoch, Is.EqualTo(3u));
                        Assert.That(deletion.Time, Is.GreaterThanOrEqualTo(creation.Time!.Value));
                        foreach (ResourceUpdatedEventTypeRecord evt in new[] { creation, deletion })
                        {
                            Assert.That(evt.SourceNode, Is.EqualTo(roles.LogicalId));
                            Assert.That(evt.SourceUrl, Is.EqualTo(kEventSourceUrl));
                            Assert.That(evt.Subject, Is.EqualTo(kLogicalXid));
                            Assert.That(evt.EventType,
                                Is.EqualTo(native.LocalNodeId(XRegistryObjectTypeIds.ResourceUpdatedEventType)));
                            Assert.That(evt.Time, Is.GreaterThan(DateTime.MinValue));
                        }
                    });
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NativeInitialVersionTimestampsUseOneInstantAsync(bool idempotentFirst)
        {
            using var output = new StringWriter(m_testOutput, CultureInfo.CurrentCulture);
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                CancellationToken ct = timeout.Token;
                await native.StartAsync(ct).ConfigureAwait(false);
                await output.WriteLineAsync(
                    $"Runtime: {Environment.Version}; ServerGC: {System.Runtime.GCSettings.IsServerGC}")
                    .ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                GroupTypeClient group = native.Client.GetGroup(groupId);
                var initialVersions = new List<ResourceSnapshot>();
                for (int index = 0; index < 3; index++)
                {
                    string resourceId = $"clock{index}";
                    NodeId firstId;
                    if (idempotentFirst)
                    {
                        (NodeId exactId, string assignedId, uint handle, bool created) = await group
                            .GetOrCreateResourceAsync(resourceId, string.Empty, false, ct).ConfigureAwait(false);
                        Assert.Multiple(() =>
                        {
                            Assert.That(exactId.IsNull, Is.False);
                            Assert.That(assignedId, Is.Not.Empty);
                            Assert.That(handle, Is.Zero);
                            Assert.That(created, Is.True);
                        });
                        firstId = exactId;
                    }
                    else
                    {
                        (NodeId exactId, string assignedId, uint handle) = await group
                            .CreateResourceAsync(resourceId, "v1", false, ct).ConfigureAwait(false);
                        Assert.Multiple(() =>
                        {
                            Assert.That(exactId.IsNull, Is.False);
                            Assert.That(assignedId, Is.EqualTo("v1"));
                            Assert.That(handle, Is.Zero);
                        });
                        firstId = exactId;
                    }

                    ArrayOf<ReferenceDescription> resources = await BrowseResourcesAsync(native, groupId, ct)
                        .ConfigureAwait(false);
                    NodeId logicalId = native.LocalNodeId(FindReference(resources, native.Name(resourceId)).NodeId);
                    ResourceSnapshot first = await ReadResourceSnapshotAsync(native, firstId, ct)
                        .ConfigureAwait(false);
                    initialVersions.Add(first);
                    ResourceSnapshot logicalFirst = await ReadResourceSnapshotAsync(native, logicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaFirst = await ReadMetaSnapshotAsync(native, logicalId, ct).ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(logicalId, Is.Not.EqualTo(firstId));
                        Assert.That(logicalFirst.CreatedAt, Is.EqualTo(first.CreatedAt));
                        Assert.That(logicalFirst.ModifiedAt, Is.EqualTo(first.ModifiedAt));
                        Assert.That(metaFirst.Epoch, Is.EqualTo(1u));
                        Assert.That(metaFirst.ModifiedAt, Is.EqualTo(metaFirst.CreatedAt));
                    });

                    (NodeId secondId, string secondAssignedId, uint secondHandle) = await group
                        .CreateResourceAsync(resourceId, "v2", false, ct).ConfigureAwait(false);
                    ResourceSnapshot second = await ReadResourceSnapshotAsync(native, secondId, ct)
                        .ConfigureAwait(false);
                    initialVersions.Add(second);
                    ResourceSnapshot firstAfter = await ReadResourceSnapshotAsync(native, firstId, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot logicalSecond = await ReadResourceSnapshotAsync(native, logicalId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaSecond = await ReadMetaSnapshotAsync(native, logicalId, ct)
                        .ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(secondId, Is.Not.EqualTo(firstId));
                        Assert.That(secondAssignedId, Is.EqualTo("v2"));
                        Assert.That(secondHandle, Is.Zero);
                        Assert.That(firstAfter, Is.EqualTo(first));
                        Assert.That(logicalSecond.CreatedAt, Is.EqualTo(second.CreatedAt));
                        Assert.That(logicalSecond.ModifiedAt, Is.EqualTo(second.ModifiedAt));
                        Assert.That(metaSecond.CreatedAt, Is.EqualTo(metaFirst.CreatedAt));
                        Assert.That(metaSecond.Epoch, Is.EqualTo(metaFirst.Epoch + 1));
                    });

                    (NodeId selectedId, string selectedVersion, uint selectedHandle, bool wasCreated) = await group
                        .GetOrCreateResourceAsync(resourceId, string.Empty, false, ct).ConfigureAwait(false);
                    ResourceSnapshot secondAfter = await ReadResourceSnapshotAsync(native, secondId, ct)
                        .ConfigureAwait(false);
                    MetaSnapshot metaAfterLookup = await ReadMetaSnapshotAsync(native, logicalId, ct)
                        .ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(selectedId, Is.EqualTo(secondId));
                        Assert.That(selectedVersion, Is.EqualTo("v2"));
                        Assert.That(selectedHandle, Is.Zero);
                        Assert.That(wasCreated, Is.False);
                        Assert.That(secondAfter, Is.EqualTo(second));
                        Assert.That(metaAfterLookup, Is.EqualTo(metaSecond));
                    });
                }

                foreach (ResourceSnapshot version in initialVersions)
                {
                    await output.WriteLineAsync(
                        $"{version.ResourceId}/{version.VersionId}: " +
                        $"CreatedAt={version.CreatedAt.Value}; ModifiedAt={version.ModifiedAt.Value}")
                        .ConfigureAwait(false);
                }
                Assert.Multiple(() =>
                {
                    foreach (ResourceSnapshot version in initialVersions)
                    {
                        Assert.That(version.Epoch, Is.EqualTo(1u));
                        Assert.That(version.ModifiedAt, Is.EqualTo(version.CreatedAt),
                            $"{version.ResourceId}/{version.VersionId} must start at one exact commit instant.");
                    }
                });
            }
        }

        [TearDown]
        public void TearDown()
        {
            if (m_testOutput.Length != 0 &&
                TestContext.CurrentContext.Result.Outcome.Status != TestStatus.Passed)
            {
                TestContext.Out.Write(m_testOutput.ToString());
            }
            m_testOutput.Clear();
        }

        private static async Task CommitChunksAsync(
            ResourceTypeClient resource,
            ByteString document,
            CancellationToken ct)
        {
            uint handle = await resource.OpenAsync(6, ct).ConfigureAwait(false);
            await resource.WriteAsync(handle, ByteString.From(document.Span[..2]), ct).ConfigureAwait(false);
            await resource.WriteAsync(handle, ByteString.From(document.Span[2..]), ct).ConfigureAwait(false);
            await resource.CloseAsync(handle, ct).ConfigureAwait(false);
        }

        private static async Task AssertServiceFailureAsync(Func<Task> action, StatusCode expected)
        {
            await Assert.ThatAsync(
                action,
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(expected))
                .ConfigureAwait(false);
        }

        private static async Task AssertReadAsync(
            ResourceTypeClient resource,
            uint handle,
            int length,
            ByteString expected,
            ulong position,
            CancellationToken ct)
        {
            ByteString bytes = await resource.ReadAsync(handle, length, ct).ConfigureAwait(false);
            ulong actualPosition = await resource.GetPositionAsync(handle, ct).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(bytes, Is.EqualTo(expected));
                Assert.That(actualPosition, Is.EqualTo(position));
            });
        }

        private static async Task CloseSessionAsync(ISession session)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(kOperationTimeout));
            StatusCode status = await session.CloseAsync(kOperationTimeout, true, cleanup.Token).ConfigureAwait(false);
            Assert.That(status, Is.EqualTo(StatusCodes.Good));
        }

        private static async Task AssertWireContractsAsync(NativeFixture native, CancellationToken ct)
        {
            ArrayOf<WireArgument> resourceInputs =
            [
                new("ResourceId", UaDataTypeIds.String),
                new("VersionId", UaDataTypeIds.String),
                new("RequestFileOpen", UaDataTypeIds.Boolean)
            ];
            ArrayOf<WireArgument> resourceOutputs =
            [
                new("ResourceNodeId", UaDataTypeIds.NodeId),
                new("AssignedVersionId", UaDataTypeIds.String),
                new("FileHandle", UaDataTypeIds.UInt32)
            ];
            ArrayOf<MethodContract> contracts =
            [
                new(
                    XRegistryMethodIds.RegistryType_CreateGroup,
                    ModelId(stock: 63521, cloud: 27),
                    [new("GroupId", UaDataTypeIds.String)],
                    [new("GroupNodeId", UaDataTypeIds.NodeId)]),
                new(
                    XRegistryMethodIds.RegistryType_GetOrCreateGroup,
                    ModelId(stock: 63524, cloud: 30),
                    [new("GroupId", UaDataTypeIds.String)],
                    [new("GroupNodeId", UaDataTypeIds.NodeId), new("Created", UaDataTypeIds.Boolean)]),
                new(XRegistryMethodIds.GroupType_CreateResource, ModelId(stock: 63537, cloud: 43),
                    resourceInputs, resourceOutputs),
                new(
                    XRegistryMethodIds.GroupType_GetOrCreateResource,
                    ModelId(stock: 63540, cloud: 46),
                    resourceInputs,
                    [.. resourceOutputs, new("Created", UaDataTypeIds.Boolean)]),
                new(
                    XRegistryMethodIds.ResourceType_Delete,
                    ModelId(stock: 63559, cloud: 65),
                    [new("ExpectedEpoch", UaDataTypeIds.UInt32)],
                    []),
                new(
                    XRegistryMethodIds.AttributesType_AddAttribute,
                    ModelId(stock: 63501, cloud: 6),
                    [
                        new("Key", UaDataTypeIds.String),
                        new("Value", UaDataTypeIds.String),
                        new("ExpectedEpoch", UaDataTypeIds.UInt32)
                    ],
                    []),
                new(
                    XRegistryMethodIds.AttributesType_RemoveAttribute,
                    ModelId(stock: 63503, cloud: 8),
                    [new("Key", UaDataTypeIds.String), new("ExpectedEpoch", UaDataTypeIds.UInt32)],
                    [])
            ];

            ArrayOf<DataValue> registryEpoch = await native.ReadPropertiesAsync(
                native.Client.RegistryNodeId, [native.Name("Epoch")], ct).ConfigureAwait(false);
            Assert.That(DecodeUInt32(registryEpoch[0]), Is.GreaterThan(0u));
            foreach (MethodContract contract in contracts.ToList())
            {
                NodeId methodId = native.LocalNodeId(contract.MethodId);
                Assert.That(methodId, Is.EqualTo(new NodeId(contract.NumericId, native.NamespaceIndex)));
                ArrayOf<ReferenceDescription> properties = await native
                    .BrowseAsync(methodId, UaReferenceTypeIds.HasProperty, NodeClass.Variable, ct)
                    .ConfigureAwait(false);
                await AssertArgumentsAsync(native, properties, "InputArguments", contract.Inputs, ct)
                    .ConfigureAwait(false);
                await AssertArgumentsAsync(native, properties, "OutputArguments", contract.Outputs, ct)
                    .ConfigureAwait(false);
            }
        }

        private static uint ModelId(uint stock, uint cloud)
        {
            return cloud;
        }

        private static async Task AssertArgumentsAsync(
            NativeFixture native,
            ArrayOf<ReferenceDescription> properties,
            string propertyName,
            ArrayOf<WireArgument> expected,
            CancellationToken ct)
        {
            List<ReferenceDescription> matches =
            [
                .. properties.ToList().Where(reference => reference.BrowseName.Name == propertyName)
            ];
            if (expected.Count == 0)
            {
                Assert.That(matches, Is.Empty, "This type method declares no OutputArguments property.");
                return;
            }

            Assert.That(matches, Has.Count.EqualTo(1), propertyName);
            ReferenceDescription property = matches[0];
            Assert.Multiple(() =>
            {
                Assert.That(property.BrowseName, Is.EqualTo(new QualifiedName(propertyName)));
                Assert.That(property.NodeClass, Is.EqualTo(NodeClass.Variable));
                Assert.That(native.LocalNodeId(property.TypeDefinition), Is.EqualTo(UaVariableTypeIds.PropertyType));
            });
            ArrayOf<DataValue> values = await native.ReadValuesAsync(
                [new ReadValueId { NodeId = native.LocalNodeId(property.NodeId), AttributeId = Attributes.Value }],
                ct).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(values[0].WrappedValue.TypeInfo.BuiltInType, Is.EqualTo(BuiltInType.ExtensionObject));
                Assert.That(values[0].WrappedValue.TypeInfo.ValueRank, Is.EqualTo(ValueRanks.OneDimension));
            });
            Assert.That(
                values[0].WrappedValue.TryGetValue(out ArrayOf<Argument> arguments, native.Session.MessageContext),
                Is.True,
                propertyName + " must decode as Argument[].");
            Assert.That(arguments.Count, Is.EqualTo(expected.Count), propertyName);
            for (int index = 0; index < expected.Count; index++)
            {
                Argument argument = arguments[index];
                WireArgument expectedArgument = expected[index];
                Assert.Multiple(() =>
                {
                    Assert.That(argument.Name, Is.EqualTo(expectedArgument.Name));
                    Assert.That(argument.DataType, Is.EqualTo(expectedArgument.DataType));
                    Assert.That(argument.ValueRank, Is.EqualTo(ValueRanks.Scalar));
                    Assert.That(argument.ArrayDimensions, Is.Empty);
                });
            }
        }

        private static async Task<ArrayOf<ReferenceDescription>> BrowseResourcesAsync(
            NativeFixture native,
            NodeId groupId,
            CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> groupCollections = await native.BrowseAsync(
                native.Client.RegistryNodeId, UaReferenceTypeIds.Organizes, NodeClass.Object, ct).ConfigureAwait(false);
            ReferenceDescription groups = FindReference(groupCollections, native.Name("groups"));
            Assert.That(groupCollections.ToList().Exists(item => native.LocalNodeId(item.NodeId) == groupId), Is.False);
            ArrayOf<ReferenceDescription> members = await native.BrowseAsync(
                native.LocalNodeId(groups.NodeId), UaReferenceTypeIds.Organizes, NodeClass.Object, ct)
                .ConfigureAwait(false);
            Assert.That(native.LocalNodeId(FindReference(members, native.Name("schemas")).NodeId), Is.EqualTo(groupId));
            ArrayOf<ReferenceDescription> collections = await native.BrowseAsync(
                groupId, UaReferenceTypeIds.Organizes, NodeClass.Object, ct).ConfigureAwait(false);
            Assert.That(collections.Count, Is.EqualTo(1));
            ReferenceDescription folder = FindReference(collections, native.Name("resources"));
            Assert.That(native.LocalNodeId(folder.TypeDefinition),
                Is.EqualTo(native.LocalNodeId(XRegistryObjectTypeIds.ResourceCollectionType)));
            NodeId folderId = native.LocalNodeId(folder.NodeId);
            ArrayOf<DataValue> name = await native.ReadPropertiesAsync(folderId, [native.Name("CollectionName")], ct)
                .ConfigureAwait(false);
            Assert.That(DecodeString(name[0]), Is.EqualTo("resources"));
            return await native.BrowseAsync(
                folderId, UaReferenceTypeIds.Organizes, NodeClass.Object, ct).ConfigureAwait(false);
        }

        private static async Task<ResourceRoles> BrowseRolesAsync(
            NativeFixture native,
            NodeId groupId,
            CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> resources = await BrowseResourcesAsync(native, groupId, ct)
                .ConfigureAwait(false);
            Assert.That(
                resources,
                Has.Count.EqualTo(1),
                "The collection exposes one logical Resource, not its Versions.");
            ReferenceDescription logical = FindReference(resources, native.Name("pump"));
            AssertObjectReference(native, logical, XRegistryObjectTypeIds.ResourceType, 63002u);
            NodeId logicalId = native.LocalNodeId(logical.NodeId);
            ArrayOf<ReferenceDescription> components = await native
                .BrowseAsync(logicalId, UaReferenceTypeIds.HasComponent, NodeClass.Object, ct)
                .ConfigureAwait(false);
            ReferenceDescription versions = FindReference(components, native.Name("Versions"));
            AssertObjectReference(native, versions, XRegistryObjectTypeIds.ResourceVersionsType, 63025u);
            NodeId versionsId = native.LocalNodeId(versions.NodeId);
            ArrayOf<ReferenceDescription> exactVersions = await native
                .BrowseAsync(versionsId, UaReferenceTypeIds.Organizes, NodeClass.Object, ct)
                .ConfigureAwait(false);
            Assert.That(logicalId, Is.Not.EqualTo(versionsId));
            return new ResourceRoles(logicalId, versionsId, exactVersions);
        }

        private static async Task AssertStableRolesAsync(
            NativeFixture native,
            NodeId groupId,
            ResourceRoles original,
            ArrayOf<(string VersionId, NodeId NodeId)> expectedVersions,
            CancellationToken ct)
        {
            ResourceRoles current = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(current.LogicalId, Is.EqualTo(original.LogicalId));
                Assert.That(current.VersionsId, Is.EqualTo(original.VersionsId));
            });
            AssertVersionSet(native, current, expectedVersions);
        }

        private static void AssertVersionSet(
            NativeFixture native,
            ResourceRoles roles,
            ArrayOf<(string VersionId, NodeId NodeId)> expected)
        {
            Assert.That(roles.Versions.Count, Is.EqualTo(expected.Count));
            Assert.That(
                roles.Versions.ToList().Select(reference => reference.BrowseName.Name),
                Is.EquivalentTo(expected.ToList().Select(version => version.VersionId)));
            var identities = new List<NodeId> { roles.LogicalId, roles.VersionsId };
            foreach ((string versionId, NodeId exactId) in expected)
            {
                ReferenceDescription version = FindReference(roles.Versions, native.Name(versionId));
                AssertObjectReference(native, version, XRegistryObjectTypeIds.ResourceType, 63002u);
                NodeId browsedId = native.LocalNodeId(version.NodeId);
                Assert.That(browsedId, Is.EqualTo(exactId));
                identities.Add(browsedId);
            }
            Assert.That(
                identities,
                Is.Unique,
                "Logical Resource, Versions container and exact Versions are separate nodes.");
        }

        private static void AssertObjectReference(
            NativeFixture native,
            ReferenceDescription reference,
            ExpandedNodeId generatedTypeId,
            uint numericTypeId)
        {
            NodeId typeId = native.LocalNodeId(generatedTypeId);
            NodeId expected = generatedTypeId == XRegistryObjectTypeIds.ResourceType
                ? new NodeId(RegistrationTestOwner.ResourceType, native.NamespaceIndex)
                : generatedTypeId == XRegistryObjectTypeIds.ResourceVersionsType
                    ? new NodeId(RegistrationTestOwner.VersionsType, native.NamespaceIndex)
                    : typeId;
            Assert.Multiple(() =>
            {
                Assert.That(reference.IsForward, Is.True);
                Assert.That(reference.NodeClass, Is.EqualTo(NodeClass.Object));
                Assert.That(reference.BrowseName.NamespaceIndex, Is.EqualTo(native.NamespaceIndex));
                Assert.That(native.LocalNodeId(reference.TypeDefinition), Is.EqualTo(expected));
            });
        }

        private static ReferenceDescription FindReference(
            ArrayOf<ReferenceDescription> references,
            QualifiedName browseName)
        {
            List<ReferenceDescription> matches =
            [
                .. references.ToList().Where(reference => reference.BrowseName.Name == browseName.Name)
            ];
            Assert.That(matches, Has.Count.EqualTo(1), $"Expected one native child named {browseName}.");
            Assert.That(matches[0].BrowseName, Is.EqualTo(browseName));
            return matches[0];
        }

        private static async Task<ResourceSnapshot> ReadResourceSnapshotAsync(
            NativeFixture native,
            NodeId resourceId,
            CancellationToken ct)
        {
            ArrayOf<DataValue> values = await native.ReadPropertiesAsync(resourceId,
                [native.Name("Xid"), native.Name("Epoch"), native.Name("CreatedAt"), native.Name("ModifiedAt"),
                    new QualifiedName("Size")], ct).ConfigureAwait(false);
            ArrayOf<DataValue> names = await native.ReadValuesAsync(
                [new ReadValueId { NodeId = resourceId, AttributeId = Attributes.BrowseName }], ct)
                .ConfigureAwait(false);
            Assert.That(names[0].WrappedValue.TryGetValue(out QualifiedName browseName), Is.True);
            Assert.That(browseName.NamespaceIndex, Is.EqualTo(native.NamespaceIndex));
            string name = browseName.Name ?? throw new AssertionException("Resource BrowseName has no name.");
            string xid = DecodeString(values[0]);
            ArrayOf<ReferenceDescription> properties = await native.BrowseAsync(
                resourceId, UaReferenceTypeIds.HasProperty, NodeClass.Variable, ct).ConfigureAwait(false);
            string?[] propertyNames = [.. properties.ToList().Select(property => property.BrowseName.Name)];
            Assert.That(propertyNames, Does.Not.Contain("ResourceId"));
            string version;
            if (xid.IndexOf("/versions/", StringComparison.Ordinal) >= 0)
            {
                Assert.That(propertyNames, Does.Not.Contain("VersionId"));
                version = name;
            }
            else
            {
                ArrayOf<DataValue> designation = await native.ReadPropertiesAsync(
                    resourceId, [native.Name("VersionId")], ct).ConfigureAwait(false);
                version = DecodeString(designation[0]);
            }
            NodeId labelsId = await ReadLabelsIdAsync(native, resourceId, "Labels", ct).ConfigureAwait(false);
            var snapshot = new ResourceSnapshot(name, version, xid, DecodeUInt32(values[1]),
                DecodeDateTime(values[2]), DecodeDateTime(values[3]), DecodeUInt64(values[4]), labelsId);
            Assert.Multiple(() =>
            {
                Assert.That(snapshot.Epoch, Is.GreaterThan(0u));
                Assert.That(snapshot.CreatedAt, Is.GreaterThan(DateTimeUtc.MinValue));
                Assert.That(snapshot.ModifiedAt, Is.GreaterThanOrEqualTo(snapshot.CreatedAt));
            });
            return snapshot;
        }

        private static async Task<MetaSnapshot> ReadMetaSnapshotAsync(
            NativeFixture native,
            NodeId logicalId,
            CancellationToken ct)
        {
            ArrayOf<DataValue> values = await native.ReadPropertiesAsync(
                logicalId,
                [native.Name("MetaEpoch"), native.Name("MetaCreatedAt"), native.Name("MetaModifiedAt")],
                ct).ConfigureAwait(false);
            NodeId labelsId = await ReadLabelsIdAsync(native, logicalId, "MetaLabels", ct).ConfigureAwait(false);
            var snapshot = new MetaSnapshot(
                DecodeUInt32(values[0]),
                DecodeDateTime(values[1]),
                DecodeDateTime(values[2]),
                labelsId);
            Assert.Multiple(() =>
            {
                Assert.That(snapshot.Epoch, Is.GreaterThan(0u));
                Assert.That(snapshot.CreatedAt, Is.GreaterThan(DateTimeUtc.MinValue));
                Assert.That(snapshot.ModifiedAt, Is.GreaterThanOrEqualTo(snapshot.CreatedAt));
            });
            return snapshot;
        }

        private static async Task<NodeId> ReadLabelsIdAsync(
            NativeFixture native,
            NodeId resourceId,
            string labelsName,
            CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> components = await native
                .BrowseAsync(resourceId, UaReferenceTypeIds.HasComponent, NodeClass.Object, ct)
                .ConfigureAwait(false);
            ReferenceDescription labels = FindReference(components, native.Name(labelsName));
            AssertObjectReference(native, labels, XRegistryObjectTypeIds.AttributesType, 63003u);
            return native.LocalNodeId(labels.NodeId);
        }

        private static async Task AssertEmptyLabelsAsync(NativeFixture native, NodeId labelsId, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> labels = await native
                .BrowseAsync(labelsId, UaReferenceTypeIds.HasProperty, NodeClass.Variable, ct)
                .ConfigureAwait(false);
            Assert.That(labels, Is.Empty, "Creating or committing a Version must not invent labels.");
        }

        private static async Task AssertNoVersionsComponentAsync(
            NativeFixture native,
            NodeId exactId,
            CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> components = await native
                .BrowseAsync(exactId, UaReferenceTypeIds.HasComponent, NodeClass.Object, ct)
                .ConfigureAwait(false);
            Assert.That(
                components.ToList().Select(reference => reference.BrowseName.Name),
                Does.Not.Contain("Versions"),
                "Only a logical Resource owns a Versions container.");
        }

        private static void AssertResourceIdentity(ResourceSnapshot snapshot, string versionId, string xid)
        {
            Assert.Multiple(() =>
            {
                Assert.That(snapshot.ResourceId,
                    Is.EqualTo(xid.IndexOf("/versions/", StringComparison.Ordinal) >= 0 ? versionId : "pump"));
                Assert.That(snapshot.VersionId, Is.EqualTo(versionId));
                Assert.That(snapshot.Xid, Is.EqualTo(xid));
            });
        }

        private static void AssertDefaultProjection(ResourceSnapshot logical, ResourceSnapshot exact)
        {
            Assert.Multiple(() =>
            {
                Assert.That(logical.VersionId, Is.EqualTo(exact.VersionId));
                Assert.That(logical.Epoch, Is.EqualTo(exact.Epoch));
                Assert.That(logical.Size, Is.EqualTo(exact.Size));
            });
        }

        private static async Task CommitDocumentAsync(
            ResourceTypeClient resource,
            ByteString document,
            CancellationToken ct)
        {
            uint handle = await resource.OpenAsync(2, ct).ConfigureAwait(false);
            await resource.WriteDocumentAsync(handle, document, 2, ct).ConfigureAwait(false);
        }

        private static async Task AssertDocumentAsync(
            NativeFixture native,
            NodeId resourceId,
            ByteString expected,
            CancellationToken ct)
        {
            ByteString actual = await native.Client.GetResource(resourceId)
                .ReadDocumentAsync(2, ct)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(actual.Length, Is.EqualTo(expected.Length));
                Assert.That(actual, Is.EqualTo(expected));
            });
        }

        private static async Task AssertAbsentAsync(
            NativeFixture native,
            ArrayOf<NodeId> nodeIds,
            CancellationToken ct)
        {
            ReadResponse response = await native.Session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                [
                    .. nodeIds.ToList().Select(nodeId =>
                        new ReadValueId { NodeId = nodeId, AttributeId = Attributes.NodeClass })
                ],
                ct).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results.Count, Is.EqualTo(nodeIds.Count));
            for (int index = 0; index < nodeIds.Count; index++)
            {
                DataValue value = response.Results[index];
                Assert.Multiple(() =>
                {
                    Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown), $"{nodeIds[index]}");
                    Assert.That(value.WrappedValue.IsNull, Is.True);
                });
            }
        }

        private static string DecodeString(in DataValue value)
        {
            AssertScalar(value.WrappedValue, BuiltInType.String);
            Assert.That(value.WrappedValue.TryGetValue(out string result), Is.True);
            return result;
        }

        private static uint DecodeUInt32(in DataValue value)
        {
            AssertScalar(value.WrappedValue, BuiltInType.UInt32);
            Assert.That(value.WrappedValue.TryGetValue(out uint result), Is.True);
            return result;
        }

        private static ulong DecodeUInt64(in DataValue value)
        {
            AssertScalar(value.WrappedValue, BuiltInType.UInt64);
            Assert.That(value.WrappedValue.TryGetValue(out ulong result), Is.True);
            return result;
        }

        private static DateTimeUtc DecodeDateTime(in DataValue value)
        {
            AssertScalar(value.WrappedValue, BuiltInType.DateTime);
            Assert.That(value.WrappedValue.TryGetValue(out DateTimeUtc result), Is.True);
            return result;
        }

        private static void AssertScalar(Variant value, BuiltInType builtInType)
        {
            Assert.Multiple(() =>
            {
                Assert.That(value.TypeInfo.BuiltInType, Is.EqualTo(builtInType));
                Assert.That(value.TypeInfo.ValueRank, Is.EqualTo(ValueRanks.Scalar));
            });
        }

        private sealed record ResourceRoles(
            NodeId LogicalId,
            NodeId VersionsId,
            ArrayOf<ReferenceDescription> Versions);

        private sealed record ResourceSnapshot(
            string ResourceId,
            string VersionId,
            string Xid,
            uint Epoch,
            DateTimeUtc CreatedAt,
            DateTimeUtc ModifiedAt,
            ulong Size,
            NodeId LabelsId);

        private sealed record MetaSnapshot(
            uint Epoch,
            DateTimeUtc CreatedAt,
            DateTimeUtc ModifiedAt,
            NodeId LabelsId);

        private readonly record struct WireArgument(string Name, NodeId DataType);

        private sealed record MethodContract(
            ExpandedNodeId MethodId,
            uint NumericId,
            ArrayOf<WireArgument> Inputs,
            ArrayOf<WireArgument> Outputs);

        private sealed class NativeUpdates(NativeFixture native) : IAsyncDisposable
        {
            public ArrayOf<ResourceUpdatedEventTypeRecord> ResourceUpdates => [.. m_resourceUpdates];

            public ArrayOf<VersionUpdatedEventTypeRecord> VersionUpdates => [.. m_versionUpdates];

            public async Task StartAsync(CancellationToken ct)
            {
                CreateSubscriptionResponse subscription = await native.Session.CreateSubscriptionAsync(
                    null, 100, 1200, 20, 0, true, 0, ct).ConfigureAwait(false);
                Assert.That(subscription.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                m_subscriptionId = subscription.SubscriptionId;
                EventRecordDecoderRegistry decoders = new EventRecordDecoderRegistry()
                    .RegisterxRegistryDecoders(native.Session.NamespaceUris);
                EventFilter resourceFilter = ResourceUpdatedEventTypeRecord.EventFilters.Build(
                    native.Session.NamespaceUris, decoders);
                EventFilter versionFilter = VersionUpdatedEventTypeRecord.EventFilters.Build(
                    native.Session.NamespaceUris, decoders);
                Cloud436EventAssertions.HasNoChangedField(
                    resourceFilter.SelectClauses.ToList().Select(clause => clause.BrowsePath.Span.ToArray()));
                Cloud436EventAssertions.HasNoChangedField(
                    versionFilter.SelectClauses.ToList().Select(clause => clause.BrowsePath.Span.ToArray()));
                CreateMonitoredItemsResponse created = await native.Session.CreateMonitoredItemsAsync(
                    null,
                    m_subscriptionId,
                    TimestampsToReturn.Neither,
                    [
                        MonitoredItem(native.Client.RegistryNodeId, 1, resourceFilter),
                        MonitoredItem(Ua.ObjectIds.Server, 2, versionFilter)
                    ],
                    ct).ConfigureAwait(false);
                Assert.That(created.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(created.Results.Count, Is.EqualTo(2));
                foreach (MonitoredItemCreateResult item in created.Results)
                {
                    Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
                }
            }

            public async Task WaitForPairAsync(uint epoch, CancellationToken ct)
            {
                while (!m_resourceUpdates.Any(evt => evt.Epoch == epoch) ||
                    !m_versionUpdates.Any(evt => evt.Epoch == epoch))
                {
                    await PublishAsync(ct).ConfigureAwait(false);
                }
            }

            public async Task<ResourceUpdatedEventTypeRecord> WaitForResourceAsync(
                NodeId sourceId, uint versionEpoch, CancellationToken ct)
            {
                while (!m_resourceUpdates.Any(Matches))
                {
                    await PublishAsync(ct).ConfigureAwait(false);
                }
                return m_resourceUpdates.Single(Matches);

                bool Matches(ResourceUpdatedEventTypeRecord evt) =>
                    evt.SourceNode == sourceId && evt.Epoch == versionEpoch;
            }

            public async ValueTask DisposeAsync()
            {
                if (m_subscriptionId != 0)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(kOperationTimeout));
                    DeleteSubscriptionsResponse deleted = await native.Session.DeleteSubscriptionsAsync(
                        null, [m_subscriptionId], cleanup.Token).ConfigureAwait(false);
                    Assert.That(deleted.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                    Assert.That(deleted.Results.Count, Is.EqualTo(1));
                    Assert.That(deleted.Results[0], Is.EqualTo(StatusCodes.Good));
                }
            }

            private async Task PublishAsync(CancellationToken ct)
            {
                PublishResponse response = await native.Session.PublishAsync(null, m_acknowledgements, ct)
                    .ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.SubscriptionId, Is.EqualTo(m_subscriptionId));
                foreach (StatusCode result in response.Results)
                {
                    Assert.That(result, Is.EqualTo(StatusCodes.Good));
                }
                m_acknowledgements = response.AvailableSequenceNumbers.ConvertAll(sequence =>
                    new SubscriptionAcknowledgement
                    {
                        SubscriptionId = m_subscriptionId,
                        SequenceNumber = sequence
                    });
                foreach (ExtensionObject notification in response.NotificationMessage.NotificationData)
                {
                    Assert.That(notification.TryGetValue(out EventNotificationList? events), Is.True);
                    foreach (EventFieldList evt in events!.Events)
                    {
                        if (evt.ClientHandle == 1)
                        {
                            ResourceUpdatedEventTypeRecord? decoded =
                                ResourceUpdatedEventTypeRecord.Decoder.Decode(evt.EventFields.Span.ToArray());
                            Assert.That(decoded, Is.Not.Null);
                            m_resourceUpdates.Add(decoded!);
                        }
                        else
                        {
                            Assert.That(evt.ClientHandle, Is.EqualTo(2u));
                            VersionUpdatedEventTypeRecord? decoded =
                                VersionUpdatedEventTypeRecord.Decoder.Decode(evt.EventFields.Span.ToArray());
                            Assert.That(decoded, Is.Not.Null);
                            m_versionUpdates.Add(decoded!);
                        }
                    }
                }
            }

            private static MonitoredItemCreateRequest MonitoredItem(NodeId source, uint handle, EventFilter filter)
            {
                return new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = source, AttributeId = Attributes.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = handle,
                        SamplingInterval = 0,
                        QueueSize = 100,
                        DiscardOldest = true,
                        Filter = new ExtensionObject(filter)
                    }
                };
            }

            private readonly List<ResourceUpdatedEventTypeRecord> m_resourceUpdates = [];
            private readonly List<VersionUpdatedEventTypeRecord> m_versionUpdates = [];
            private ArrayOf<SubscriptionAcknowledgement> m_acknowledgements;
            private uint m_subscriptionId;
        }

        private sealed class NativeFixture : IAsyncDisposable
        {
            public NativeFixture(bool allowAnonymousWrite = true, IServerAuthorizationPolicy? policy = null)
            {
                Telemetry = NUnitTelemetryContext.Create(true);
                m_services = new ServiceCollection()
                    .AddXRegistryContentIdProvider<XRegistryServerTestHarness.FakeContentIdProvider>()
                    .AddXRegistryServer(options =>
                    {
                        options.AllowAnonymousWrite = allowAnonymousWrite;
                        options.EventsEnabled = true;
                        options.EventSourceUrl = kEventSourceUrl;
                    })
                    .BuildServiceProvider();
                m_options = m_services.GetRequiredService<XRegistryServerOptions>();
                m_factory = new NativeNodeManagerFactory(m_options);
                m_server = new ServerFixture<NativeServer>(telemetry => new NativeServer(telemetry, m_factory, policy))
                {
                    UriScheme = Utils.UriSchemeOpcTcp,
                    SecurityNone = false,
                    AutoAccept = true
                };
                m_clientApplication = new ApplicationInstance(Telemetry)
                {
                    ApplicationName = "RegistryRolesClient",
                    ApplicationType = ApplicationType.Client
                };
                m_pkiRoot = Path.Combine(Path.GetTempPath(), "ua-rg", Path.GetRandomFileName());
            }

            public ITelemetryContext Telemetry { get; }

            public ISession Session =>
                m_session ?? throw new InvalidOperationException("The native session is not open.");

            public GenericXRegistryClient Client =>
                m_client ?? throw new InvalidOperationException("The native client is not initialized.");

            public ushort NamespaceIndex => Client.NamespaceIndex;

            public PropertyState<uint> GroupEpoch(NodeId groupId)
            {
                return ((GroupState)m_factory.Manager!.Find(groupId)!).Epoch!;
            }

            public async Task StartAsync(CancellationToken ct)
            {
                IXRegistryResourceStore store = m_services.GetRequiredService<IXRegistryResourceStore>();
                IResourceContentIdProvider contentProvider = m_services
                    .GetRequiredService<IResourceContentIdProvider>();
                Assert.Multiple(() =>
                {
                    Assert.That(m_services.GetRequiredService<XRegistryServerOptions>(), Is.SameAs(m_options));
                    Assert.That(m_services.GetRequiredService<IXRegistryResourceStore>(), Is.SameAs(store));
                    Assert.That(
                        m_services.GetRequiredService<IResourceContentIdProvider>(),
                        Is.SameAs(contentProvider));
                    Assert.That(m_options.ResourceStore, Is.SameAs(store));
                    Assert.That(m_options.ContentIdProvider, Is.SameAs(contentProvider));
                    Assert.That(contentProvider, Is.TypeOf<XRegistryServerTestHarness.FakeContentIdProvider>());
                    Assert.That(m_options.EventsEnabled, Is.True);
                    Assert.That(m_options.EventSourceUrl, Is.EqualTo(kEventSourceUrl));
                });

                await m_server.StartAsync(Path.Combine(m_pkiRoot, "s")).ConfigureAwait(false);
                Assert.That(m_factory.UsedOptions, Is.SameAs(m_options));
                string clientPkiRoot = Path.Combine(m_pkiRoot, "c");
                ArrayOf<CertificateIdentifier> certificates =
                    ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                        "CN=RegistryRolesClient, O=OPC Foundation, DC=localhost",
                        CertificateStoreType.Directory,
                        clientPkiRoot);
                m_clientConfiguration = await m_clientApplication
                    .Build("urn:localhost:ua:RegistryRolesClient", "urn:ua:RegistryRolesClient")
                    .SetMaxByteStringLength(4 * 1024 * 1024)
                    .SetMaxArrayLength(1024 * 1024)
                    .AsClient()
                    .AddSecurityConfiguration(certificates, clientPkiRoot)
                    .SetAutoAcceptUntrustedCertificates(true)
                    .SetRejectSHA1SignedCertificates(true)
                    .CreateAsync(ct)
                    .ConfigureAwait(false);
                bool hasCertificate = await m_clientApplication
                    .CheckApplicationInstanceCertificatesAsync(true, ct: ct)
                    .ConfigureAwait(false);
                Assert.That(
                    hasCertificate,
                    Is.True,
                    "The isolated client certificate store must contain a certificate.");

                ServerConfiguration serverConfiguration = m_server.Config?.ServerConfiguration
                    ?? throw new InvalidOperationException("The server configuration is not initialized.");
                var discoveryUrl = new Uri(serverConfiguration.BaseAddresses[0]);
                Assert.Multiple(() =>
                {
                    Assert.That(discoveryUrl.Scheme, Is.EqualTo(Utils.UriSchemeOpcTcp));
                    Assert.That(discoveryUrl.IsLoopback, Is.True);
                    Assert.That(discoveryUrl.Port, Is.EqualTo(m_server.Port));
                    Assert.That(discoveryUrl.Port, Is.GreaterThan(0));
                });
                var endpointConfiguration = EndpointConfiguration.Create(m_clientConfiguration);
                endpointConfiguration.OperationTimeout = kOperationTimeout;
                using DiscoveryClient discovery = await DiscoveryClient.CreateAsync(
                    m_clientConfiguration,
                    discoveryUrl,
                    endpointConfiguration,
                    ct: ct).ConfigureAwait(false);
                ArrayOf<EndpointDescription> endpoints;
                try
                {
                    endpoints = await discovery.GetEndpointsAsync(default, ct).ConfigureAwait(false);
                }
                finally
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(kOperationTimeout));
                    await discovery.CloseAsync(cleanup.Token).ConfigureAwait(false);
                }

                EndpointDescription selected = endpoints.ToList().Single(endpoint =>
                    endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                    endpoint.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
                m_endpoint = new ConfiguredEndpoint(null, selected, endpointConfiguration);
                m_session = await CreateSessionAsync(ct).ConfigureAwait(false);
                m_client = new GenericXRegistryClient(m_session, Telemetry);
                var connectedUrl = new Uri(m_session.ConfiguredEndpoint.Description.EndpointUrl
                    ?? throw new InvalidOperationException("The connected endpoint has no URL."));
                Assert.Multiple(() =>
                {
                    Assert.That(m_session.Connected, Is.True);
                    Assert.That(m_session.SessionId.IsNull, Is.False);
                    Assert.That(m_session.ConfiguredEndpoint.Description.SecurityMode,
                        Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                    Assert.That(m_session.ConfiguredEndpoint.Description.SecurityPolicyUri,
                        Is.EqualTo(SecurityPolicies.Basic256Sha256));
                    Assert.That(connectedUrl.Scheme, Is.EqualTo(Utils.UriSchemeOpcTcp));
                    Assert.That(connectedUrl.IsLoopback, Is.True);
                    Assert.That(connectedUrl.Port, Is.EqualTo(m_server.Port));
                    Assert.That(m_session.Identity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
                    Assert.That(m_session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri),
                        Is.EqualTo((int)NamespaceIndex));
                    Assert.That(Client.RegistryNodeId, Is.EqualTo(new NodeId(65000u, NamespaceIndex)));
                });
            }

            /// <summary>
            /// Creates an additional caller-owned session using the same isolated client and identity.
            /// </summary>
            /// <exception cref="InvalidOperationException">
            /// The client configuration is not initialized, the encrypted endpoint has not been discovered,
            /// or the discovered endpoint has no URL.
            /// </exception>
            public async Task<ISession> CreateSessionAsync(CancellationToken ct)
            {
                ApplicationConfiguration configuration = m_clientConfiguration
                    ?? throw new InvalidOperationException("The client configuration is not initialized.");
                ConfiguredEndpoint endpoint = m_endpoint
                    ?? throw new InvalidOperationException("The encrypted endpoint has not been discovered.");
                var endpointUrl = new Uri(endpoint.Description.EndpointUrl
                    ?? throw new InvalidOperationException("The discovered endpoint has no URL."));
                Assert.Multiple(() =>
                {
                    Assert.That(endpointUrl.Scheme, Is.EqualTo(Utils.UriSchemeOpcTcp));
                    Assert.That(endpointUrl.IsLoopback, Is.True);
                    Assert.That(endpointUrl.Port, Is.EqualTo(m_server.Port));
                    Assert.That(endpoint.Description.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                    Assert.That(endpoint.Description.SecurityPolicyUri, Is.EqualTo(SecurityPolicies.Basic256Sha256));
                });
                ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                    configuration,
                    endpoint,
                    false,
                    true,
                    "RegistryRoles",
                    60000u,
                    m_identity,
                    default,
                    ct).ConfigureAwait(false);
                session.DeleteSubscriptionsOnClose = true;
                return session;
            }

            public QualifiedName Name(string name)
            {
                return new QualifiedName(name, NamespaceIndex);
            }

            public NodeId LocalNodeId(ExpandedNodeId expandedId)
            {
                Assert.That(expandedId.ServerIndex, Is.Zero, "Role references must remain on the local native server.");
                var nodeId = ExpandedNodeId.ToNodeId(expandedId, Session.NamespaceUris);
                Assert.That(nodeId.IsNull, Is.False, $"The native namespace table must resolve {expandedId}.");
                return nodeId;
            }

            public async Task<ArrayOf<ReferenceDescription>> BrowseAsync(
                NodeId parentId,
                NodeId referenceTypeId,
                NodeClass nodeClass,
                CancellationToken ct)
            {
                BrowseResponse response = await Session.BrowseAsync(
                    null,
                    new ViewDescription(),
                    2u,
                    [
                        new BrowseDescription
                        {
                            NodeId = parentId,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = referenceTypeId,
                            IncludeSubtypes = false,
                            NodeClassMask = (uint)nodeClass,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    ],
                    ct).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results, Has.Count.EqualTo(1));
                BrowseResult page = response.Results[0];
                ByteString continuationPoint = page.ContinuationPoint;
                var references = new List<ReferenceDescription>();
                try
                {
                    while (true)
                    {
                        Assert.That(page.StatusCode, Is.EqualTo(StatusCodes.Good), $"Browse {parentId}.");
                        foreach (ReferenceDescription reference in page.References)
                        {
                            Assert.Multiple(() =>
                            {
                                Assert.That(reference.IsForward, Is.True);
                                Assert.That(reference.ReferenceTypeId, Is.EqualTo(referenceTypeId));
                                Assert.That(reference.NodeClass, Is.EqualTo(nodeClass));
                            });
                            references.Add(reference);
                        }
                        if (continuationPoint.IsEmpty)
                        {
                            break;
                        }

                        BrowseNextResponse next = await Session
                            .BrowseNextAsync(null, false, [continuationPoint], ct)
                            .ConfigureAwait(false);
                        Assert.That(next.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                        Assert.That(next.Results, Has.Count.EqualTo(1));
                        page = next.Results[0];
                        continuationPoint = page.ContinuationPoint;
                    }
                }
                finally
                {
                    if (!continuationPoint.IsEmpty)
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(kOperationTimeout));
                        BrowseNextResponse released = await Session
                            .BrowseNextAsync(null, true, [continuationPoint], cleanup.Token)
                            .ConfigureAwait(false);
                        Assert.That(released.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                        foreach (BrowseResult result in released.Results)
                        {
                            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                        }
                    }
                }
                return [.. references];
            }

            public async Task<ArrayOf<DataValue>> ReadPropertiesAsync(
                NodeId parentId,
                ArrayOf<QualifiedName> names,
                CancellationToken ct)
            {
                ArrayOf<ReferenceDescription> properties = await BrowseAsync(
                    parentId,
                    UaReferenceTypeIds.HasProperty,
                    NodeClass.Variable,
                    ct).ConfigureAwait(false);
                ArrayOf<ReadValueId> requests =
                [
                    .. names.ToList().Select(name => new ReadValueId
                    {
                        NodeId = LocalNodeId(FindReference(properties, name).NodeId),
                        AttributeId = Attributes.Value
                    })
                ];
                return await ReadValuesAsync(requests, ct).ConfigureAwait(false);
            }

            public async Task<ArrayOf<DataValue>> ReadValuesAsync(
                ArrayOf<ReadValueId> requests,
                CancellationToken ct)
            {
                ReadResponse response = await Session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    requests,
                    ct).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results.Count, Is.EqualTo(requests.Count));
                for (int index = 0; index < requests.Count; index++)
                {
                    Assert.That(
                        response.Results[index].StatusCode,
                        Is.EqualTo(StatusCodes.Good),
                        $"Read {requests[index].NodeId}, attribute {requests[index].AttributeId}.");
                }
                return response.Results;
            }

            public async ValueTask DisposeAsync()
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                try
                {
                    if (m_session != null)
                    {
                        try
                        {
                            if (m_session.Connected)
                            {
                                using var cleanup = new CancellationTokenSource(
                                    TimeSpan.FromMilliseconds(kOperationTimeout));
                                StatusCode status = await m_session
                                    .CloseAsync(kOperationTimeout, true, cleanup.Token)
                                    .ConfigureAwait(false);
                                Assert.That(status, Is.EqualTo(StatusCodes.Good));
                            }
                        }
                        finally
                        {
                            await m_session.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    try
                    {
                        if (m_server.Application != null)
                        {
                            await m_server.StopAsync().ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        try
                        {
                            await m_clientApplication.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            try
                            {
                                ICertificateManager? certificateManager =
                                    m_clientConfiguration?.CertificateManager;
                                if (certificateManager is IAsyncDisposable asyncCertificateManager)
                                {
                                    await asyncCertificateManager.DisposeAsync().ConfigureAwait(false);
                                }
                                else if (certificateManager is IDisposable disposableCertificateManager)
                                {
                                    disposableCertificateManager.Dispose();
                                }
                            }
                            finally
                            {
                                try
                                {
                                    await m_services.DisposeAsync().ConfigureAwait(false);
                                }
                                finally
                                {
                                    if (Directory.Exists(m_pkiRoot))
                                    {
                                        Directory.Delete(m_pkiRoot, recursive: true);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            private readonly ServiceProvider m_services;
            private readonly XRegistryServerOptions m_options;
            private readonly NativeNodeManagerFactory m_factory;
            private readonly ServerFixture<NativeServer> m_server;
            private readonly ApplicationInstance m_clientApplication;
            private readonly IUserIdentity m_identity = new UserIdentity(new AnonymousIdentityToken());
            private readonly string m_pkiRoot;
            private ApplicationConfiguration? m_clientConfiguration;
            private ConfiguredEndpoint? m_endpoint;
            private ISession? m_session;
            private GenericXRegistryClient? m_client;
            private bool m_disposed;
        }

        private sealed class NativeServer : ReferenceServer
        {
            public NativeServer(
                ITelemetryContext telemetry,
                IAsyncNodeManagerFactory factory,
                IServerAuthorizationPolicy? policy)
                : base(telemetry)
            {
                if (policy is not null)
                {
                    Services.AddSingleton(policy);
                }
                AddNodeManager(factory);
            }
        }

        private sealed class NativeNodeManagerFactory : IAsyncNodeManagerFactory
        {
            public NativeNodeManagerFactory(XRegistryServerOptions options)
            {
                Options = options ?? throw new ArgumentNullException(nameof(options));
            }

            public XRegistryServerOptions Options { get; }

            public XRegistryServerOptions? UsedOptions { get; private set; }

            public RegistrationTestOwner? Manager { get; private set; }

            public ArrayOf<string> NamespacesUris => [Options.RegistryNamespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UsedOptions = Options;
                Manager = new RegistrationTestOwner(server, configuration, Options);
                return new ValueTask<IAsyncNodeManager>(Manager);
            }
        }

        private readonly StringBuilder m_testOutput = new();
        private const string kLogicalXid = "/groups/schemas/resources/pump";
        private const string kEventSourceUrl = "https://registry.example.test";
        private const int kOperationTimeout = 10000;

        [Test]
        public async Task NativeGroupCollectionOwnsIdentityAndGuardsLabelChangesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId root = native.Client.RegistryNodeId;
                ArrayOf<DataValue> registry = await native.ReadPropertiesAsync(root,
                    [native.Name("RegistryId"), native.Name("Xid"), native.Name("Epoch"),
                        native.Name("CreatedAt"), native.Name("ModifiedAt"), native.Name("SpecVersion"),
                        native.Name("EventSourceUrl")], ct).ConfigureAwait(false);
                Assert.That(DecodeString(registry[0]), Is.Not.Null.And.Not.Empty);
                Assert.That(DecodeString(registry[1]), Is.EqualTo("/"));
                Assert.That(DecodeUInt32(registry[2]), Is.EqualTo(1u));
                Assert.That(DecodeDateTime(registry[3]), Is.GreaterThan(DateTimeUtc.MinValue));
                Assert.That(DecodeDateTime(registry[4]), Is.GreaterThanOrEqualTo(DecodeDateTime(registry[3])));
                Assert.That(DecodeString(registry[5]), Is.Not.Null.And.Not.Empty);
                Assert.That(DecodeString(registry[6]), Is.EqualTo(kEventSourceUrl));
                Assert.That(Uri.TryCreate(DecodeString(registry[6]), UriKind.Absolute, out _), Is.True);

                ArrayOf<ReferenceDescription> components = await native.BrowseAsync(
                    root, UaReferenceTypeIds.HasComponent, NodeClass.Object, ct).ConfigureAwait(false);
                FindReference(components, native.Name("Labels"));
                TestContext.Out.WriteLine("Registry object components: " +
                    string.Join(", ", components.ToList().Select(item => item.BrowseName.Name)));
                ArrayOf<ReferenceDescription> folders = await native.BrowseAsync(
                    root, UaReferenceTypeIds.Organizes, NodeClass.Object, ct).ConfigureAwait(false);
                Assert.That(folders.Count, Is.EqualTo(1));
                ReferenceDescription folder = FindReference(folders, native.Name("groups"));
                Assert.That(native.LocalNodeId(folder.TypeDefinition),
                    Is.EqualTo(native.LocalNodeId(XRegistryObjectTypeIds.GroupCollectionType)));
                NodeId folderId = native.LocalNodeId(folder.NodeId);
                ArrayOf<ReferenceDescription> properties = await native.BrowseAsync(
                    folderId, UaReferenceTypeIds.HasProperty, NodeClass.Variable, ct).ConfigureAwait(false);
                Assert.That(properties.ToList().Select(p => p.BrowseName.Name), Is.EquivalentTo(["CollectionName"]));
                Assert.That(await native.BrowseAsync(folderId, UaReferenceTypeIds.Organizes, NodeClass.Object, ct)
                    .ConfigureAwait(false), Is.Empty);

                RegistryTypeClient client = native.Client.GetRegistry(root);
                (NodeId groupId, bool created) = await client.GetOrCreateGroupAsync("schemas", ct)
                    .ConfigureAwait(false);
                Assert.That(created, Is.True);
                Assert.That(groupId.IsNull, Is.False);
                (NodeId existingId, bool repeated) = await client.GetOrCreateGroupAsync("schemas", ct)
                    .ConfigureAwait(false);
                Assert.That(repeated, Is.False);
                Assert.That(existingId, Is.EqualTo(groupId));
                ArrayOf<ReferenceDescription> members = await native.BrowseAsync(
                    folderId, UaReferenceTypeIds.Organizes, NodeClass.Object, ct).ConfigureAwait(false);
                Assert.That(members.Count, Is.EqualTo(1));
                ReferenceDescription group = FindReference(members, native.Name("schemas"));
                Assert.That(native.LocalNodeId(group.NodeId), Is.EqualTo(groupId));
                await AssertConcreteTypeAsync(native, group.TypeDefinition, XRegistryObjectTypeIds.GroupType, ct)
                    .ConfigureAwait(false);
                NodeId owner = await InverseOwnerAsync(native, groupId, UaReferenceTypeIds.Organizes, ct)
                    .ConfigureAwait(false);
                Assert.That(owner, Is.EqualTo(folderId));
                ArrayOf<DataValue> name = await native.ReadPropertiesAsync(owner, [native.Name("CollectionName")], ct)
                    .ConfigureAwait(false);
                Assert.That(DecodeString(name[0]), Is.EqualTo("groups"));
                properties = await native.BrowseAsync(groupId, UaReferenceTypeIds.HasProperty, NodeClass.Variable, ct)
                    .ConfigureAwait(false);
                Assert.That(properties.ToList().Select(p => p.BrowseName.Name),
                    Does.Not.Contain("GroupId").And.Not.Contain("CollectionName"));
                Assert.That(await BrowseResourcesAsync(native, groupId, ct).ConfigureAwait(false), Is.Empty);

                NodeId labelsId = await ReadLabelsIdAsync(native, groupId, "Labels", ct).ConfigureAwait(false);
                var labels = new AttributesTypeClient(native.Session, labelsId, native.Telemetry);
                OwnerState initial = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                Assert.That(initial.Xid, Is.EqualTo("/groups/schemas"));
                Assert.That(initial.Epoch, Is.EqualTo(1u));
                DateTimeUtc start = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                await CallWithoutOutputsAsync(native, labelsId, "AddAttribute",
                    [new Variant("PlantArea"), new Variant("north"), new Variant(initial.Epoch)],
                    StatusCodes.Good, ct).ConfigureAwait(false);
                DateTimeUtc end = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                OwnerState added = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                Assert.That(added.Epoch, Is.EqualTo(initial.Epoch + 1));
                Assert.That(added.ModifiedAt, Is.InRange(start, end));
                await AssertOnlyLabelAsync(native, labelsId, "PlantArea", "north", ct).ConfigureAwait(false);

                var events = new RegistryEvents(native);
                await using (events.ConfigureAwait(false))
                {
                    await events.StartAsync(ct).ConfigureAwait(false);
                    string[] invalidKeys = [string.Empty, new string('x', 513), "a\u001fb", "a\u0085b"];
                    foreach (string key in invalidKeys)
                    {
                        await CallWithoutOutputsAsync(native, labelsId, "AddAttribute",
                            [new Variant(key), new Variant("unused"), new Variant(added.Epoch)],
                            StatusCodes.BadInvalidArgument, ct).ConfigureAwait(false);
                        await AssertUnchangedAsync().ConfigureAwait(false);
                    }
                    await CallWithoutOutputsAsync(native, labelsId, "AddAttribute",
                        [new Variant("PlantArea"), new Variant("west"), new Variant(initial.Epoch)],
                        StatusCodes.BadInvalidState, ct).ConfigureAwait(false);
                    await AssertUnchangedAsync().ConfigureAwait(false);
                    await CallWithoutOutputsAsync(native, labelsId, "RemoveAttribute",
                        [new Variant("PlantArea"), new Variant(initial.Epoch)], StatusCodes.BadInvalidState, ct)
                        .ConfigureAwait(false);
                    await AssertUnchangedAsync().ConfigureAwait(false);

                    await labels.AddAttributeAsync("PlantArea", "west", 0, ct).ConfigureAwait(false);
                    OwnerState replaced = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    Assert.That(replaced.Epoch, Is.EqualTo(added.Epoch + 1));
                    await AssertOnlyLabelAsync(native, labelsId, "PlantArea", "west", ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct, (XRegistryObjectTypeIds.GroupUpdatedEventType, groupId, added.Xid))
                        .ConfigureAwait(false);
                    await labels.RemoveAttributeAsync("PlantArea", replaced.Epoch, ct).ConfigureAwait(false);
                    await AssertEmptyLabelsAsync(native, labelsId, ct).ConfigureAwait(false);
                    OwnerState removed = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    Assert.That(removed.Epoch, Is.EqualTo(replaced.Epoch + 1));
                    await events.ExpectAsync(ct, (XRegistryObjectTypeIds.GroupUpdatedEventType, groupId, added.Xid))
                        .ConfigureAwait(false);
                    foreach (uint guard in new[] { removed.Epoch, 0u })
                    {
                        await CallWithoutOutputsAsync(native, labelsId, "RemoveAttribute",
                            [new Variant("PlantArea"), new Variant(guard)], StatusCodes.BadInvalidArgument, ct)
                            .ConfigureAwait(false);
                        await events.ExpectAsync(ct).ConfigureAwait(false);
                        OwnerState after = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                        Assert.That(after, Is.EqualTo(removed));
                        await AssertEmptyLabelsAsync(native, labelsId, ct).ConfigureAwait(false);
                    }

                    string boundary = new string('x', 511) + "\U0001F600";
                    await CallWithoutOutputsAsync(native, labelsId, "AddAttribute",
                        [new Variant(boundary), new Variant(string.Empty), new Variant(removed.Epoch)],
                        StatusCodes.Good, ct).ConfigureAwait(false);
                    await AssertOnlyLabelAsync(native, labelsId, boundary, string.Empty, ct).ConfigureAwait(false);
                    OwnerState accepted = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    Assert.That(accepted.Epoch, Is.EqualTo(removed.Epoch + 1));
                }

                async Task AssertUnchangedAsync()
                {
                    await events.ExpectAsync(ct).ConfigureAwait(false);
                    Assert.That(await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false), Is.EqualTo(added));
                    await AssertOnlyLabelAsync(native, labelsId, "PlantArea", "north", ct).ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task NativeExhaustedGroupLabelEpochRejectsChangesWithoutEventsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                NodeId labelsId = await ReadLabelsIdAsync(native, groupId, "Labels", ct).ConfigureAwait(false);
                var events = new RegistryEvents(native);
                await using (events.ConfigureAwait(false))
                {
                    await events.StartAsync(ct).ConfigureAwait(false);
                    var labels = new AttributesTypeClient(native.Session, labelsId, native.Telemetry);
                    await labels.AddAttributeAsync("owner", "plant-1", 0, ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct, (XRegistryObjectTypeIds.GroupUpdatedEventType, groupId,
                        "/groups/schemas")).ConfigureAwait(false);
                    native.GroupEpoch(groupId).Value = uint.MaxValue;
                    OwnerState before = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    Assert.That(before.Epoch, Is.EqualTo(uint.MaxValue));
                    await AssertOnlyLabelAsync(native, labelsId, "owner", "plant-1", ct).ConfigureAwait(false);

                    foreach (uint guard in new[] { before.Epoch, 0u })
                    {
                        await RejectAsync("RemoveAttribute", [new Variant("missing"), new Variant(guard)],
                            StatusCodes.BadInvalidArgument).ConfigureAwait(false);
                        await RejectAsync("AddAttribute",
                            [new Variant("other"), new Variant("value"), new Variant(guard)],
                            StatusCodes.BadOutOfRange).ConfigureAwait(false);
                        await RejectAsync("RemoveAttribute", [new Variant("owner"), new Variant(guard)],
                            StatusCodes.BadOutOfRange).ConfigureAwait(false);
                    }
                    await RejectAsync("RemoveAttribute", [new Variant("missing"), new Variant(before.Epoch - 1)],
                        StatusCodes.BadInvalidState).ConfigureAwait(false);

                    async Task RejectAsync(string method, ArrayOf<Variant> arguments, StatusCode expected)
                    {
                        await CallWithoutOutputsAsync(native, labelsId, method, arguments, expected, ct)
                            .ConfigureAwait(false);
                        await events.ExpectAsync(ct).ConfigureAwait(false);
                        OwnerState after = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                        Assert.That(after, Is.EqualTo(before));
                        await AssertOnlyLabelAsync(native, labelsId, "owner", "plant-1", ct).ConfigureAwait(false);
                    }
                }
            }
        }

        [Test]
        public async Task NativeGuardedLabelCallsRejectUnavailableGroupEpochAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                NodeId labelsId = await ReadLabelsIdAsync(native, groupId, "Labels", ct).ConfigureAwait(false);
                var labels = new AttributesTypeClient(native.Session, labelsId, native.Telemetry);
                await labels.AddAttributeAsync("owner", "plant-1", 0, ct).ConfigureAwait(false);
                OwnerState before = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                Assert.That(before.Epoch, Is.Positive);
                await AssertOnlyLabelAsync(native, labelsId, "owner", "plant-1", ct).ConfigureAwait(false);
                var events = new RegistryEvents(native);
                await using (events.ConfigureAwait(false))
                {
                    await events.StartAsync(ct).ConfigureAwait(false);
                    // Remove the authoritative stored value, not the browsable Epoch Property.
                    PropertyState<uint> epoch = native.GroupEpoch(groupId);
                    epoch.WrappedValue = Variant.Null;
                    Assert.That(epoch.WrappedValue.IsNull, Is.True);
                    await CallWithoutOutputsAsync(native, labelsId, "AddAttribute",
                        [new Variant("other"), new Variant("value"), new Variant(before.Epoch)],
                        StatusCodes.BadInvalidState, ct).ConfigureAwait(false);
                    await AssertUnchangedAsync().ConfigureAwait(false);
                    await CallWithoutOutputsAsync(native, labelsId, "RemoveAttribute",
                        [new Variant("owner"), new Variant(before.Epoch)], StatusCodes.BadInvalidState, ct)
                        .ConfigureAwait(false);
                    await AssertUnchangedAsync().ConfigureAwait(false);

                    async Task AssertUnchangedAsync()
                    {
                        await events.ExpectAsync(ct).ConfigureAwait(false);
                        Assert.That(native.GroupEpoch(groupId).WrappedValue.IsNull, Is.True);
                        ArrayOf<DataValue> times = await native.ReadPropertiesAsync(
                            groupId, [native.Name("ModifiedAt")], ct).ConfigureAwait(false);
                        Assert.That(DecodeDateTime(times[0]), Is.EqualTo(before.ModifiedAt));
                        await AssertOnlyLabelAsync(native, labelsId, "owner", "plant-1", ct).ConfigureAwait(false);
                    }
                }
            }
        }

        [Test]
        public async Task NativeLabelGuardsRejectInterveningGroupUpdatesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var policy = new Mock<ServerAuthorizationPolicy> { CallBase = true };
            var native = new NativeFixture(policy: policy.Object);
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                NodeId labelsId = await ReadLabelsIdAsync(native, groupId, "Labels", ct).ConfigureAwait(false);
                var labels = new AttributesTypeClient(native.Session, labelsId, native.Telemetry);
                await labels.AddAttributeAsync("owner", "initial", 0, ct).ConfigureAwait(false);
                var events = new RegistryEvents(native);
                await using (events.ConfigureAwait(false))
                {
                    await events.StartAsync(ct).ConfigureAwait(false);
                    ISession peer = await native.CreateSessionAsync(ct).ConfigureAwait(false);
                    await using (peer.ConfigureAwait(false))
                    {
                        try
                        {
                            await InterleaveAsync("AddAttribute", peer).ConfigureAwait(false);
                            await InterleaveAsync("RemoveAttribute", peer).ConfigureAwait(false);
                        }
                        finally
                        {
                            await CloseSessionAsync(peer).ConfigureAwait(false);
                        }
                    }
                }

                async Task InterleaveAsync(string method, ISession caller)
                {
                    OwnerState before = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    Assert.That(before.Epoch, Is.Positive);
                    var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    policy.Setup(p => p.AuthorizeAsync(It.IsAny<ISystemContext>(),
                        It.Is<ServerAuthorizationRequest>(r =>
                            r.Decision == ServerAuthorizationDecision.XRegistryWrite &&
                            r.ApplicationId == labelsId), It.IsAny<CancellationToken>()))
                        .Returns(async (ISystemContext context, ServerAuthorizationRequest request,
                            CancellationToken cancellationToken) =>
                        {
                            ServiceResult access = ServerAuthorizationPolicy.Default.Authorize(context, request);
                            if (ServiceResult.IsGood(access) && entered.TrySetResult(true))
                            {
                                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            return access;
                        });
                    ArrayOf<Variant> inputs = method == "AddAttribute"
                        ? [new Variant("owner"), new Variant("rejected"), new Variant(before.Epoch)]
                        : [new Variant("owner"), new Variant(before.Epoch)];
                    Task pending = CallWithoutOutputsAsync(native, labelsId, method, inputs,
                        StatusCodes.BadInvalidState, ct, caller);
                    OwnerState winner;
                    try
                    {
                        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                        await labels.AddAttributeAsync("owner", method, before.Epoch, ct).ConfigureAwait(false);
                        winner = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                        Assert.That(winner.Epoch, Is.EqualTo(before.Epoch + 1));
                        await AssertOnlyLabelAsync(native, labelsId, "owner", method, ct).ConfigureAwait(false);
                        await events.ExpectAsync(ct,
                            (XRegistryObjectTypeIds.GroupUpdatedEventType, groupId, winner.Xid)).ConfigureAwait(false);
                        Assert.That(pending.IsCompleted, Is.False);
                    }
                    finally
                    {
                        release.TrySetResult(true);
                    }
                    await pending.ConfigureAwait(false);
                    await events.ExpectAsync(ct).ConfigureAwait(false);
                    Assert.That(await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false), Is.EqualTo(winner));
                    await AssertOnlyLabelAsync(native, labelsId, "owner", method, ct).ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task NativeLogicalLabelsAndMetaLabelsEnforceIndependentEpochsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                (NodeId exactId, _, _) = await native.Client.GetGroup(groupId)
                    .CreateResourceAsync("pump", "v3", false, ct).ConfigureAwait(false);
                var payload = ByteString.From(12, 35, 76, 29);
                await CommitDocumentAsync(native.Client.GetResource(exactId), payload, ct).ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                ResourceSnapshot logical = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot exact = await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false);
                MetaSnapshot meta = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false);
                AssertDefaultProjection(logical, exact);
                var labels = new AttributesTypeClient(native.Session, logical.LabelsId, native.Telemetry);
                DateTimeUtc start = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                await labels.AddAttributeAsync("Area", "line-4", exact.Epoch, ct).ConfigureAwait(false);
                DateTimeUtc end = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                ResourceSnapshot selected = await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false);
                Assert.That(selected.Epoch, Is.EqualTo(exact.Epoch + 1));
                Assert.That(selected.ModifiedAt, Is.InRange(start, end));
                Assert.That(await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false),
                    Is.EqualTo(meta));
                await AssertOnlyLabelAsync(native, selected.LabelsId, "Area", "line-4", ct).ConfigureAwait(false);
                await AssertOnlyLabelAsync(native, logical.LabelsId, "Area", "line-4", ct).ConfigureAwait(false);

                var metadata = new AttributesTypeClient(native.Session, meta.LabelsId, native.Telemetry);
                start = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                await metadata.AddAttributeAsync("Area", "factory", meta.Epoch, ct).ConfigureAwait(false);
                end = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                MetaSnapshot committed = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.That(committed.Epoch, Is.EqualTo(meta.Epoch + 1));
                Assert.That(committed.ModifiedAt, Is.InRange(start, end));
                Assert.That(committed.CreatedAt, Is.EqualTo(meta.CreatedAt));
                ResourceSnapshot current = await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false);
                Assert.That(current, Is.EqualTo(selected));
                AssertDefaultProjection(
                    await ReadResourceSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false), current);
                Assert.That(current.Epoch, Is.Not.Zero.And.Not.EqualTo(committed.Epoch));
                await AssertOnlyLabelAsync(native, committed.LabelsId, "Area", "factory", ct).ConfigureAwait(false);

                await CallWithoutOutputsAsync(native, committed.LabelsId, "AddAttribute",
                    [new Variant("Area"), new Variant("other"), new Variant(current.Epoch)],
                    StatusCodes.BadInvalidState, ct).ConfigureAwait(false);
                Assert.That(await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false),
                    Is.EqualTo(committed));
                Assert.That(await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false),
                    Is.EqualTo(selected));
                await AssertOnlyLabelAsync(native, committed.LabelsId, "Area", "factory", ct).ConfigureAwait(false);
                await AssertOnlyLabelAsync(native, logical.LabelsId, "Area", "line-4", ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, roles.LogicalId, payload, ct).ConfigureAwait(false);
                await metadata.AddAttributeAsync("Area", "other", committed.Epoch, ct).ConfigureAwait(false);
                await AssertOnlyLabelAsync(native, committed.LabelsId, "Area", "other", ct).ConfigureAwait(false);
                MetaSnapshot recovered = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.That(recovered.Epoch, Is.EqualTo(committed.Epoch + 1));
            }
        }

        [Test]
        public async Task NativeUploadPublishesOnCloseAndHonorsPrefixAndEraseModesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                (NodeId exactId, string assigned, uint handle) = await native.Client.GetGroup(groupId)
                    .CreateResourceAsync("pump", "1", true, ct).ConfigureAwait(false);
                Assert.That(assigned, Is.EqualTo("1"));
                Assert.That(handle, Is.Not.Zero);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                AssertVersionSet(native, roles, [("1", exactId)]);
                ResourceTypeClient file = native.Client.GetResource(exactId);
                ResourceSnapshot initial = await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false);
                AssertResourceIdentity(initial, "1", kLogicalXid + "/versions/1");
                Assert.That(initial.Epoch, Is.EqualTo(1u));
                Assert.That(initial.Size, Is.Zero);
                Assert.That(initial.ModifiedAt, Is.EqualTo(initial.CreatedAt));
                MetaSnapshot meta = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false);
                Assert.That(meta.Epoch, Is.EqualTo(1u));
                foreach (ByteString chunk in new[] { ByteString.From(12, 34), ByteString.From(56, 78, 90) })
                {
                    await file.WriteAsync(handle, chunk, ct).ConfigureAwait(false);
                    Assert.That(await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false),
                        Is.EqualTo(initial));
                    Assert.That(await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false),
                        Is.EqualTo(meta));
                    ResourceSnapshot logical = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(logical, initial);
                }
                DateTimeUtc start = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                await file.CloseAsync(handle, ct).ConfigureAwait(false);
                DateTimeUtc end = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                ResourceSnapshot committed = await ReadResourceSnapshotAsync(native, exactId, ct)
                    .ConfigureAwait(false);
                Assert.That(committed.ModifiedAt, Is.InRange(start, end));
                Assert.That(committed.Epoch, Is.EqualTo(initial.Epoch + 1));
                Assert.That(committed.Size, Is.EqualTo(5ul));
                Assert.That(await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false),
                    Is.EqualTo(meta));
                var original = ByteString.From(12, 34, 56, 78, 90);
                await AssertDocumentAsync(native, roles.LogicalId, original, ct).ConfigureAwait(false);
                handle = await file.OpenAsync(2, ct).ConfigureAwait(false);
                await file.CloseAsync(handle, ct).ConfigureAwait(false);
                Assert.That(await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false),
                    Is.EqualTo(committed));
                await AssertDocumentAsync(native, exactId, original, ct).ConfigureAwait(false);

                var prefix = ByteString.From(44, 55);
                var events = new RegistryEvents(native);
                await using (events.ConfigureAwait(false))
                {
                    await events.StartAsync(ct).ConfigureAwait(false);
                    await VerifyNoOpAsync(ByteString.Empty).ConfigureAwait(false);
                    await VerifyNoOpAsync(default).ConfigureAwait(false);
                    await ReplacePrefixAsync(2, ByteString.From(44, 55, 56, 78, 90), committed.Epoch + 1)
                        .ConfigureAwait(false);
                    await ReplacePrefixAsync(6, prefix, committed.Epoch + 2).ConfigureAwait(false);
                }

                async Task VerifyNoOpAsync(ByteString data)
                {
                    uint writer = await file.OpenAsync(2, ct).ConfigureAwait(false);
                    await CallWithoutOutputsAsync(native, exactId, new QualifiedName("Write"),
                        [new Variant(writer), new Variant(data)], StatusCodes.Good, ct).ConfigureAwait(false);
                    Assert.That(await file.GetPositionAsync(writer, ct).ConfigureAwait(false), Is.Zero);
                    await file.CloseAsync(writer, ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct).ConfigureAwait(false);
                    Assert.That(await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false),
                        Is.EqualTo(committed));
                    ResourceSnapshot logical = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(logical, committed);
                    Assert.That(logical.ModifiedAt, Is.EqualTo(committed.ModifiedAt));
                    Assert.That(await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false),
                        Is.EqualTo(meta));
                    await AssertDocumentAsync(native, exactId, original, ct).ConfigureAwait(false);
                    await AssertDocumentAsync(native, roles.LogicalId, original, ct).ConfigureAwait(false);
                }

                async Task ReplacePrefixAsync(byte mode, ByteString expected, uint epoch)
                {
                    uint writer = await file.OpenAsync(mode, ct).ConfigureAwait(false);
                    Assert.That(await file.GetPositionAsync(writer, ct).ConfigureAwait(false), Is.Zero);
                    await file.WriteAsync(writer, prefix, ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct).ConfigureAwait(false);
                    await file.CloseAsync(writer, ct).ConfigureAwait(false);
                    ResourceSnapshot after = await ReadResourceSnapshotAsync(native, exactId, ct)
                        .ConfigureAwait(false);
                    Assert.That(after.Epoch, Is.EqualTo(epoch));
                    Assert.That(after.Size, Is.EqualTo((ulong)expected.Length));
                    await events.ExpectDocumentUpdateAsync(exactId, roles.LogicalId, after, ct).ConfigureAwait(false);
                    Assert.That(await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false),
                        Is.EqualTo(meta));
                    await AssertDocumentAsync(native, exactId, expected, ct).ConfigureAwait(false);
                    await AssertDocumentAsync(native, roles.LogicalId, expected, ct).ConfigureAwait(false);
                }
            }
        }

        private sealed record OwnerState(string Xid, uint Epoch, DateTimeUtc CreatedAt, DateTimeUtc ModifiedAt);

        private static async Task<OwnerState> ReadOwnerAsync(NativeFixture native, NodeId owner, CancellationToken ct)
        {
            ArrayOf<DataValue> values = await native.ReadPropertiesAsync(owner,
                [native.Name("Xid"), native.Name("Epoch"), native.Name("CreatedAt"), native.Name("ModifiedAt")],
                ct).ConfigureAwait(false);
            var state = new OwnerState(DecodeString(values[0]), DecodeUInt32(values[1]),
                DecodeDateTime(values[2]), DecodeDateTime(values[3]));
            Assert.That(state.CreatedAt, Is.GreaterThan(DateTimeUtc.MinValue));
            Assert.That(state.ModifiedAt, Is.GreaterThanOrEqualTo(state.CreatedAt));
            return state;
        }

        private static async Task<DateTimeUtc> ServerTimeAsync(NativeFixture native, CancellationToken ct)
        {
            ArrayOf<DataValue> values = await native.ReadValuesAsync(
                [new ReadValueId { NodeId = Ua.VariableIds.Server_ServerStatus_CurrentTime,
                    AttributeId = Attributes.Value }], ct).ConfigureAwait(false);
            return DecodeDateTime(values[0]);
        }

        private static async Task AssertOnlyLabelAsync(
            NativeFixture native, NodeId labels, string key, string expected, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> properties = await native.BrowseAsync(
                labels, UaReferenceTypeIds.HasProperty, NodeClass.Variable, ct).ConfigureAwait(false);
            Assert.That(properties.Count, Is.EqualTo(1));
            ReferenceDescription property = FindReference(properties, native.Name(key));
            Assert.That(native.LocalNodeId(property.TypeDefinition), Is.EqualTo(UaVariableTypeIds.PropertyType));
            NodeId id = native.LocalNodeId(property.NodeId);
            ArrayOf<DataValue> values = await native.ReadValuesAsync(
                [new ReadValueId { NodeId = id, AttributeId = Attributes.DataType },
                    new ReadValueId { NodeId = id, AttributeId = Attributes.Value }], ct).ConfigureAwait(false);
            Assert.That(values[0].WrappedValue.TryGetValue(out NodeId type), Is.True);
            Assert.That(type, Is.EqualTo(UaDataTypeIds.String));
            Assert.That(DecodeString(values[1]), Is.EqualTo(expected));
        }

        private static Task CallWithoutOutputsAsync(
            NativeFixture native, NodeId owner, string method, ArrayOf<Variant> arguments,
            StatusCode expected, CancellationToken ct, ISession? caller = null)
        {
            return CallWithoutOutputsAsync(native, owner, native.Name(method), arguments, expected, ct, caller);
        }

        private static async Task CallWithoutOutputsAsync(
            NativeFixture native, NodeId owner, QualifiedName method, ArrayOf<Variant> arguments,
            StatusCode expected, CancellationToken ct, ISession? caller = null)
        {
            ArrayOf<ReferenceDescription> methods = await native.BrowseAsync(
                owner, UaReferenceTypeIds.HasComponent, NodeClass.Method, ct).ConfigureAwait(false);
            NodeId methodId = native.LocalNodeId(FindReference(methods, method).NodeId);
            CallResponse response = await (caller ?? native.Session).CallAsync(null,
                [new CallMethodRequest { ObjectId = owner, MethodId = methodId, InputArguments = arguments }],
                ct).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(expected), method.Name);
            Assert.That(response.Results[0].OutputArguments, Is.Empty);
        }

        private static async Task<NodeId> InverseOwnerAsync(
            NativeFixture native, NodeId node, NodeId referenceType, CancellationToken ct)
        {
            BrowseResponse response = await native.Session.BrowseAsync(null, new ViewDescription(), 0,
                [
                    new BrowseDescription
                    {
                        NodeId = node,
                        BrowseDirection = BrowseDirection.Inverse,
                        ReferenceTypeId = referenceType,
                        IncludeSubtypes = false,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ], ct).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results.Count, Is.EqualTo(1));
            BrowseResult result = response.Results[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
            Assert.That(result.References.Count, Is.EqualTo(1));
            Assert.That(result.References[0].IsForward, Is.False);
            Assert.That(result.References[0].ReferenceTypeId, Is.EqualTo(referenceType));
            return native.LocalNodeId(result.References[0].NodeId);
        }

        private static async Task AssertConcreteTypeAsync(
            NativeFixture native, ExpandedNodeId type, ExpandedNodeId basis, CancellationToken ct)
        {
            NodeId concrete = native.LocalNodeId(type);
            NodeId parent = await InverseOwnerAsync(native, concrete, UaReferenceTypeIds.HasSubtype, ct)
                .ConfigureAwait(false);
            Assert.That(parent, Is.EqualTo(native.LocalNodeId(basis)));
            ArrayOf<DataValue> values = await native.ReadValuesAsync(
                [new ReadValueId { NodeId = concrete, AttributeId = Attributes.IsAbstract },
                    new ReadValueId { NodeId = parent, AttributeId = Attributes.IsAbstract }], ct)
                .ConfigureAwait(false);
            Assert.That(values[0].WrappedValue.TryGetValue(out bool isAbstract), Is.True);
            Assert.That(isAbstract, Is.False);
            Assert.That(values[1].WrappedValue.TryGetValue(out bool baseIsAbstract), Is.True);
            Assert.That(baseIsAbstract, Is.True);
        }

        [Test]
        public async Task NativeCatalogPathsKeepCollectionAndVersionBoundariesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId root = native.Client.RegistryNodeId;
                NodeId groupId = await native.Client.GetRegistry(root).CreateGroupAsync("schemas", ct)
                    .ConfigureAwait(false);
                (NodeId exactId, _, _) = await native.Client.GetGroup(groupId)
                    .CreateResourceAsync("pump", "release", false, ct).ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                AssertVersionSet(native, roles, [("release", exactId)]);
                NodeId folder = await InverseOwnerAsync(native, exactId, UaReferenceTypeIds.Organizes, ct)
                    .ConfigureAwait(false);
                Assert.That(folder, Is.EqualTo(roles.VersionsId));
                NodeId logical = await InverseOwnerAsync(native, folder, UaReferenceTypeIds.HasComponent, ct)
                    .ConfigureAwait(false);
                Assert.That(logical, Is.EqualTo(roles.LogicalId));
                ArrayOf<ReferenceDescription> components = await native.BrowseAsync(
                    logical, UaReferenceTypeIds.HasComponent, NodeClass.Object, ct).ConfigureAwait(false);
                ReferenceDescription versions = FindReference(components, native.Name("Versions"));
                await AssertConcreteTypeAsync(native, versions.TypeDefinition,
                    XRegistryObjectTypeIds.ResourceVersionsType, ct).ConfigureAwait(false);
                await AssertConcreteTypeAsync(native, roles.Versions[0].TypeDefinition,
                    XRegistryObjectTypeIds.ResourceType, ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> properties = await native.BrowseAsync(
                    folder, UaReferenceTypeIds.HasProperty, NodeClass.Variable, ct).ConfigureAwait(false);
                Assert.That(properties.ToList().Select(p => p.BrowseName.Name),
                    Does.Not.Contain("Xid").And.Not.Contain("Epoch"));
                foreach (NodeClass kind in new[] { NodeClass.Variable, NodeClass.Object })
                {
                    NodeId reference = kind == NodeClass.Variable
                        ? UaReferenceTypeIds.HasProperty : UaReferenceTypeIds.HasComponent;
                    ArrayOf<ReferenceDescription> children = await native.BrowseAsync(exactId, reference, kind, ct)
                        .ConfigureAwait(false);
                    foreach (ReferenceDescription child in children)
                    {
                        Assert.That(child.BrowseName.Name, Does.Not.StartWith("Meta").And.Not.EqualTo("Versions"));
                    }
                }
                ResourceSnapshot exact = await ReadResourceSnapshotAsync(native, exactId, ct).ConfigureAwait(false);
                AssertResourceIdentity(exact, "release", kLogicalXid + "/versions/release");
                AssertResourceIdentity(await ReadResourceSnapshotAsync(native, logical, ct).ConfigureAwait(false),
                    "release", kLogicalXid);

                NodeId[] entities = [root, groupId, logical, exactId];
                ArrayOf<DataValue> notifiers = await native.ReadValuesAsync(
                    [.. entities.Select(id => new ReadValueId { NodeId = id, AttributeId = Attributes.EventNotifier })],
                    ct).ConfigureAwait(false);
                NodeId parent = Ua.ObjectIds.Server;
                for (int index = 0; index < entities.Length; index++)
                {
                    Assert.That(notifiers[index].WrappedValue.TryGetValue(out byte flags), Is.True);
                    Assert.That(flags & EventNotifiers.SubscribeToEvents, Is.Not.Zero);
                    ArrayOf<ReferenceDescription> targets = await native.BrowseAsync(
                        parent, UaReferenceTypeIds.HasNotifier, NodeClass.Object, ct).ConfigureAwait(false);
                    Assert.That(targets.ToList().Select(item => native.LocalNodeId(item.NodeId)),
                        Does.Contain(entities[index]), $"Direct notifier from {parent}");
                    parent = entities[index];
                }

                ArrayOf<DataValue> names = await native.ReadValuesAsync(
                    [.. entities.Skip(1).Select(id =>
                        new ReadValueId { NodeId = id, AttributeId = Attributes.BrowseName })], ct)
                    .ConfigureAwait(false);
                string[] expected = ["schemas", "pump", "release"];
                for (int index = 0; index < expected.Length; index++)
                {
                    Assert.That(names[index].WrappedValue.TryGetValue(out QualifiedName name), Is.True);
                    Assert.That(native.Session.NamespaceUris.GetString(name.NamespaceIndex),
                        Is.EqualTo(XRegistryWellKnown.XRegistryNamespaceUri));
                    Assert.That(name.Name, Is.EqualTo(expected[index]));
                }
                TranslateBrowsePathsToNodeIdsResponse response = await native.Session
                    .TranslateBrowsePathsToNodeIdsAsync(null,
                        [
                            PathFrom(root, "groups", "schemas"),
                            PathFrom(groupId, "resources", "pump"),
                            PathFrom(root, "groups", "missing"),
                            PathFrom(root, "schemas"),
                            PathFrom(groupId, "pump")
                        ], ct).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results.Count, Is.EqualTo(5));
                for (int index = 0; index < response.Results.Count; index++)
                {
                    BrowsePathResult result = response.Results[index];
                    if (index < 2)
                    {
                        Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                        Assert.That(result.Targets.Count, Is.EqualTo(1));
                        Assert.That(result.Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
                        Assert.That(native.LocalNodeId(result.Targets[0].TargetId),
                            Is.EqualTo(index == 0 ? groupId : logical));
                    }
                    else
                    {
                        Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNoMatch));
                        Assert.That(result.Targets, Is.Empty);
                    }
                }

                BrowsePath PathFrom(NodeId start, params string[] steps) => new()
                {
                    StartingNode = start,
                    RelativePath = new RelativePath
                    {
                        Elements = [.. steps.Select(name => new RelativePathElement
                        {
                            ReferenceTypeId = UaReferenceTypeIds.Organizes,
                            TargetName = native.Name(name),
                            IncludeSubtypes = false
                        })]
                    }
                };
            }
        }

        [TestCase("v4")]
        [TestCase("pump")]
        public async Task NativeLogicalIdentitySurvivesCommitAndAssignedDefaultAsync(string initialVersion)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId groupId = await native.Client.GetRegistry(native.Client.RegistryNodeId)
                    .CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                GroupTypeClient group = native.Client.GetGroup(groupId);
                (NodeId first, _, _) = await group.CreateResourceAsync("pump", initialVersion, false, ct)
                    .ConfigureAwait(false);
                ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                AssertVersionSet(native, roles, [(initialVersion, first)]);
                ResourceSnapshot initial = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                AssertResourceIdentity(initial, initialVersion, kLogicalXid);
                var original = ByteString.From(7, 31, 61, 88, 41);
                await CommitDocumentAsync(native.Client.GetResource(first), original, ct).ConfigureAwait(false);
                ResourceSnapshot logical = await ReadResourceSnapshotAsync(native, roles.LogicalId, ct)
                    .ConfigureAwait(false);
                ResourceSnapshot exact = await ReadResourceSnapshotAsync(native, first, ct).ConfigureAwait(false);
                AssertResourceIdentity(logical, initialVersion, kLogicalXid);
                AssertResourceIdentity(exact, initialVersion, kLogicalXid + "/versions/" + initialVersion);
                AssertDefaultProjection(logical, exact);
                Assert.That(logical.CreatedAt, Is.EqualTo(exact.CreatedAt));
                Assert.That(logical.ModifiedAt, Is.EqualTo(exact.ModifiedAt));
                Assert.That(logical.Size, Is.EqualTo((ulong)original.Length));
                ArrayOf<QualifiedName> fields = [native.Name("Format"), native.Name("ContentType")];
                ArrayOf<DataValue> projected = await native.ReadPropertiesAsync(roles.LogicalId, fields, ct)
                    .ConfigureAwait(false);
                ArrayOf<DataValue> source = await native.ReadPropertiesAsync(first, fields, ct).ConfigureAwait(false);
                Assert.That(DecodeString(projected[0]), Is.EqualTo("avro"));
                Assert.That(DecodeString(projected[0]), Is.EqualTo(DecodeString(source[0])));
                Assert.That(source[1].WrappedValue.IsNull, Is.True);
                Assert.That(projected[1].WrappedValue, Is.EqualTo(source[1].WrappedValue));
                await AssertDocumentAsync(native, roles.LogicalId, original, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, first, original, ct).ConfigureAwait(false);

                MetaSnapshot before = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false);
                DateTimeUtc start = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                (NodeId next, string assigned, uint handle) = await group
                    .CreateResourceAsync("pump", string.Empty, false, ct).ConfigureAwait(false);
                DateTimeUtc end = await ServerTimeAsync(native, ct).ConfigureAwait(false);
                Assert.That(handle, Is.Zero);
                Assert.That(assigned, Is.Not.Null.And.Not.Empty.And.Not.EqualTo(initialVersion));
                ResourceSnapshot newVersion = await ReadResourceSnapshotAsync(native, next, ct).ConfigureAwait(false);
                AssertResourceIdentity(newVersion, assigned, kLogicalXid + "/versions/" + assigned);
                Assert.That(newVersion.Epoch, Is.EqualTo(1u));
                MetaSnapshot after = await ReadMetaSnapshotAsync(native, roles.LogicalId, ct).ConfigureAwait(false);
                Assert.That(after.Epoch, Is.EqualTo(before.Epoch + 1));
                Assert.That(after.CreatedAt, Is.EqualTo(before.CreatedAt));
                Assert.That(after.ModifiedAt, Is.InRange(start, end));
                ResourceRoles current = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                Assert.That(current.LogicalId, Is.EqualTo(roles.LogicalId));
                AssertVersionSet(native, current, [(initialVersion, first), (assigned, next)]);
                ResourceSnapshot selected = await ReadResourceSnapshotAsync(native, current.LogicalId, ct)
                    .ConfigureAwait(false);
                Assert.That(selected.ResourceId, Is.EqualTo(initial.ResourceId));
                Assert.That(selected.Xid, Is.EqualTo(initial.Xid));
                AssertDefaultProjection(selected, newVersion);

                var replacement = ByteString.From(73, 64, 55);
                await CommitDocumentAsync(native.Client.GetResource(next), replacement, ct).ConfigureAwait(false);
                await AssertDocumentAsync(native, current.LogicalId, replacement, ct).ConfigureAwait(false);
                ResourceRoles browsed = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                NodeId previous = native.LocalNodeId(
                    FindReference(browsed.Versions, native.Name(initialVersion)).NodeId);
                Assert.That(previous, Is.EqualTo(first));
                await AssertDocumentAsync(native, previous, original, ct).ConfigureAwait(false);
                Assert.That(await ReadResourceSnapshotAsync(native, previous, ct).ConfigureAwait(false),
                    Is.EqualTo(exact));
            }
        }

        [Test]
        public async Task NativeDeleteGuardsPreserveOwnersUntilMatchingCallsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            var native = new NativeFixture();
            await using (native.ConfigureAwait(false))
            {
                await native.StartAsync(ct).ConfigureAwait(false);
                NodeId root = native.Client.RegistryNodeId;
                RegistryTypeClient registry = native.Client.GetRegistry(root);
                NodeId groupId = await registry.CreateGroupAsync("schemas", ct).ConfigureAwait(false);
                GroupTypeClient group = native.Client.GetGroup(groupId);
                var events = new RegistryEvents(native);
                await using (events.ConfigureAwait(false))
                {
                    await events.StartAsync(ct).ConfigureAwait(false);
                    ArrayOf<DataValue> url = await native.ReadPropertiesAsync(root, [native.Name("EventSourceUrl")], ct)
                        .ConfigureAwait(false);
                    Assert.That(DecodeString(url[0]), Is.EqualTo(kEventSourceUrl));
                    OwnerState empty = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    (NodeId firstId, _, _) = await group.CreateResourceAsync("pump", "v1", false, ct)
                        .ConfigureAwait(false);
                    ResourceRoles roles = await BrowseRolesAsync(native, groupId, ct).ConfigureAwait(false);
                    NodeId logicalId = roles.LogicalId;
                    await events.ExpectAsync(ct,
                        (XRegistryObjectTypeIds.VersionCreatedEventType, firstId, kLogicalXid + "/versions/v1"),
                        (XRegistryObjectTypeIds.ResourceCreatedEventType, logicalId, kLogicalXid),
                        (XRegistryObjectTypeIds.GroupUpdatedEventType, groupId, "/groups/schemas"))
                        .ConfigureAwait(false);
                    Assert.That(events.Epoch(XRegistryObjectTypeIds.VersionCreatedEventType), Is.EqualTo(1u));
                    Assert.That(events.CreatedMetaEpoch(), Is.EqualTo(1u));

                    (NodeId existing, bool created) = await registry.GetOrCreateGroupAsync("schemas", ct)
                        .ConfigureAwait(false);
                    (NodeId found, _, uint handle, bool added) = await group
                        .GetOrCreateResourceAsync("pump", "v1", false, ct).ConfigureAwait(false);
                    Assert.That(existing, Is.EqualTo(groupId));
                    Assert.That(created, Is.False);
                    Assert.That(found, Is.EqualTo(firstId));
                    Assert.That(added, Is.False);
                    Assert.That(handle, Is.Zero);
                    await events.ExpectAsync(ct).ConfigureAwait(false);

                    (NodeId secondId, _, _) = await group.CreateResourceAsync("pump", "v2", false, ct)
                        .ConfigureAwait(false);
                    ResourceSnapshot selected = await ReadResourceSnapshotAsync(native, secondId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(
                        await ReadResourceSnapshotAsync(native, logicalId, ct).ConfigureAwait(false), selected);
                    await events.ExpectAsync(ct,
                        (XRegistryObjectTypeIds.VersionCreatedEventType, secondId, kLogicalXid + "/versions/v2"),
                        (XRegistryObjectTypeIds.ResourceUpdatedEventType, logicalId, kLogicalXid))
                        .ConfigureAwait(false);
                    Assert.That(events.Epoch(XRegistryObjectTypeIds.ResourceUpdatedEventType),
                        Is.EqualTo(selected.Epoch));

                    ResourceTypeClient file = native.Client.GetResource(secondId);
                    var payload = ByteString.From(19, 65, 32, 84);
                    uint writer = await file.OpenAsync(6, ct).ConfigureAwait(false);
                    await file.WriteAsync(writer, payload, ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct).ConfigureAwait(false);
                    await file.CloseAsync(writer, ct).ConfigureAwait(false);
                    ResourceSnapshot second = await ReadResourceSnapshotAsync(native, secondId, ct)
                        .ConfigureAwait(false);
                    Assert.That(second.Epoch, Is.EqualTo(selected.Epoch + 1));
                    await events.ExpectAsync(ct,
                        (XRegistryObjectTypeIds.VersionUpdatedEventType, secondId, kLogicalXid + "/versions/v2"),
                        (XRegistryObjectTypeIds.ResourceUpdatedEventType, logicalId, kLogicalXid))
                        .ConfigureAwait(false);
                    Assert.That(events.Epoch(XRegistryObjectTypeIds.VersionUpdatedEventType), Is.EqualTo(second.Epoch));
                    Assert.That(events.Epoch(XRegistryObjectTypeIds.ResourceUpdatedEventType),
                        Is.EqualTo(second.Epoch));

                    OwnerState registryBefore = await ReadOwnerAsync(native, root, ct).ConfigureAwait(false);
                    OwnerState groupBefore = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    Assert.That(groupBefore.Epoch, Is.EqualTo(empty.Epoch + 1));
                    ResourceSnapshot first = await ReadResourceSnapshotAsync(native, firstId, ct).ConfigureAwait(false);
                    ResourceSnapshot logical = await ReadResourceSnapshotAsync(native, logicalId, ct)
                        .ConfigureAwait(false);
                    AssertDefaultProjection(logical, second);
                    MetaSnapshot meta = await ReadMetaSnapshotAsync(native, logicalId, ct).ConfigureAwait(false);
                    Assert.That(meta.Epoch, Is.Not.EqualTo(first.Epoch));
                    await RejectDeleteAsync(groupId, empty.Epoch).ConfigureAwait(false);
                    await AssertBothVersionsAsync().ConfigureAwait(false);
                    await RejectDeleteAsync(firstId, meta.Epoch).ConfigureAwait(false);
                    await AssertBothVersionsAsync().ConfigureAwait(false);

                    await CallWithoutOutputsAsync(native, firstId, "Delete", [new Variant(first.Epoch)],
                        StatusCodes.Good, ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct,
                        (XRegistryObjectTypeIds.VersionDeletedEventType, firstId, kLogicalXid + "/versions/v1"),
                        (XRegistryObjectTypeIds.ResourceUpdatedEventType, logicalId, kLogicalXid))
                        .ConfigureAwait(false);
                    Assert.That(events.Epoch(XRegistryObjectTypeIds.ResourceUpdatedEventType),
                        Is.EqualTo(second.Epoch));
                    await AssertAbsentAsync(native, [firstId], ct).ConfigureAwait(false);
                    MetaSnapshot survivor = await ReadMetaSnapshotAsync(native, logicalId, ct).ConfigureAwait(false);
                    Assert.That(survivor.Epoch, Is.EqualTo(meta.Epoch + 1));
                    Assert.That(survivor.Epoch, Is.Not.EqualTo(second.Epoch));
                    await AssertSurvivorAsync().ConfigureAwait(false);
                    await RejectDeleteAsync(logicalId, second.Epoch).ConfigureAwait(false);
                    await AssertSurvivorAsync().ConfigureAwait(false);

                    await CallWithoutOutputsAsync(native, logicalId, "Delete", [new Variant(survivor.Epoch)],
                        StatusCodes.Good, ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct,
                        (XRegistryObjectTypeIds.VersionDeletedEventType, secondId, kLogicalXid + "/versions/v2"),
                        (XRegistryObjectTypeIds.ResourceDeletedEventType, logicalId, kLogicalXid),
                        (XRegistryObjectTypeIds.GroupUpdatedEventType, groupId, "/groups/schemas"))
                        .ConfigureAwait(false);
                    await AssertAbsentAsync(native, [logicalId, roles.VersionsId, secondId], ct).ConfigureAwait(false);
                    Assert.That(await BrowseResourcesAsync(native, groupId, ct).ConfigureAwait(false), Is.Empty);
                    OwnerState remaining = await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false);
                    Assert.That(remaining.Epoch, Is.EqualTo(groupBefore.Epoch + 1));
                    Assert.That(await ReadOwnerAsync(native, root, ct).ConfigureAwait(false),
                        Is.EqualTo(registryBefore));
                    await CallWithoutOutputsAsync(native, groupId, "Delete", [new Variant(remaining.Epoch)],
                        StatusCodes.Good, ct).ConfigureAwait(false);
                    await events.ExpectAsync(ct,
                        (XRegistryObjectTypeIds.GroupDeletedEventType, groupId, "/groups/schemas"),
                        (XRegistryObjectTypeIds.RegistryUpdatedEventType, root, "/")).ConfigureAwait(false);
                    await AssertAbsentAsync(native, [groupId], ct).ConfigureAwait(false);
                    OwnerState final = await ReadOwnerAsync(native, root, ct).ConfigureAwait(false);
                    Assert.That(final.Epoch, Is.EqualTo(registryBefore.Epoch + 1));

                    async Task RejectDeleteAsync(NodeId target, uint guard)
                    {
                        Assert.That(guard, Is.Not.Zero);
                        await CallWithoutOutputsAsync(native, target, "Delete", [new Variant(guard)],
                            StatusCodes.BadInvalidState, ct).ConfigureAwait(false);
                        await events.ExpectAsync(ct).ConfigureAwait(false);
                    }

                    async Task AssertBothVersionsAsync()
                    {
                        await AssertStableRolesAsync(native, groupId, roles, [("v1", firstId), ("v2", secondId)], ct)
                            .ConfigureAwait(false);
                        Assert.That(await ReadResourceSnapshotAsync(native, firstId, ct).ConfigureAwait(false),
                            Is.EqualTo(first));
                        await AssertOwnersAsync(meta).ConfigureAwait(false);
                    }

                    async Task AssertSurvivorAsync()
                    {
                        await AssertStableRolesAsync(native, groupId, roles, [("v2", secondId)], ct)
                            .ConfigureAwait(false);
                        await AssertOwnersAsync(survivor).ConfigureAwait(false);
                    }

                    async Task AssertOwnersAsync(MetaSnapshot expected)
                    {
                        Assert.That(await ReadOwnerAsync(native, root, ct).ConfigureAwait(false),
                            Is.EqualTo(registryBefore));
                        Assert.That(await ReadOwnerAsync(native, groupId, ct).ConfigureAwait(false),
                            Is.EqualTo(groupBefore));
                        Assert.That(await ReadMetaSnapshotAsync(native, logicalId, ct).ConfigureAwait(false),
                            Is.EqualTo(expected));
                        Assert.That(await ReadResourceSnapshotAsync(native, logicalId, ct).ConfigureAwait(false),
                            Is.EqualTo(logical));
                        Assert.That(await ReadResourceSnapshotAsync(native, secondId, ct).ConfigureAwait(false),
                            Is.EqualTo(second));
                        await AssertDocumentAsync(native, logicalId, payload, ct).ConfigureAwait(false);
                        await AssertDocumentAsync(native, secondId, payload, ct).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// One queue observes all registry changes. A label on an unrelated Group is the delivery
        /// barrier, so a silent operation is not inferred from a timeout or a filtered event stream.
        /// </summary>
        private sealed class RegistryEvents(NativeFixture native) : IAsyncDisposable
        {
            public async Task StartAsync(CancellationToken ct)
            {
                NodeId root = native.Client.RegistryNodeId;
                m_marker = await native.Client.GetRegistry(root).CreateGroupAsync("marker", ct).ConfigureAwait(false);
                NodeId id = await ReadLabelsIdAsync(native, m_marker, "Labels", ct).ConfigureAwait(false);
                m_labels = new AttributesTypeClient(native.Session, id, native.Telemetry);
                CreateSubscriptionResponse subscription = await native.Session.CreateSubscriptionAsync(
                    null, 100, 1200, 20, 0, true, 0, ct).ConfigureAwait(false);
                Assert.That(subscription.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                m_subscription = subscription.SubscriptionId;
                var filter = new EventFilter();
                filter.AddSelectClause(Ua.ObjectTypeIds.BaseEventType, new QualifiedName("EventType"));
                filter.AddSelectClause(Ua.ObjectTypeIds.BaseEventType, new QualifiedName("SourceNode"));
                filter.AddSelectClause(Ua.ObjectTypeIds.BaseEventType, new QualifiedName("Time"));
                NodeId basis = native.LocalNodeId(XRegistryObjectTypeIds.XRegistryEventType);
                filter.AddSelectClause(basis, native.Name("Subject"));
                filter.AddSelectClause(basis, native.Name("SourceUrl"));
                filter.AddSelectClause(basis, native.Name("TxId"));
                filter.AddSelectClause(native.LocalNodeId(XRegistryObjectTypeIds.ResourceCreatedEventType),
                    native.Name("MetaEpoch"));
                foreach (ExpandedNodeId type in m_epochTypes)
                {
                    filter.AddSelectClause(native.LocalNodeId(type), native.Name("Epoch"));
                }
                CreateMonitoredItemsResponse response = await native.Session.CreateMonitoredItemsAsync(
                    null, m_subscription, TimestampsToReturn.Neither,
                    [
                        new MonitoredItemCreateRequest
                        {
                            ItemToMonitor = new ReadValueId { NodeId = root, AttributeId = Attributes.EventNotifier },
                            MonitoringMode = MonitoringMode.Reporting,
                            RequestedParameters = new MonitoringParameters
                            {
                                ClientHandle = 1,
                                SamplingInterval = 0,
                                QueueSize = 100,
                                DiscardOldest = true,
                                Filter = new ExtensionObject(filter)
                            }
                        }
                    ], ct).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results.Count, Is.EqualTo(1));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                await ExpectAsync(ct).ConfigureAwait(false);
            }

            public async Task ExpectAsync(CancellationToken ct, params (ExpandedNodeId Type, NodeId Source,
                string Subject)[] expected)
            {
                m_fields.Clear();
                await m_labels!.AddAttributeAsync("sequence", (++m_sequence).ToString(CultureInfo.InvariantCulture),
                    0, ct).ConfigureAwait(false);
                bool delivered = false;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(kOperationTimeout));
                DateTimeUtc? time = null;
                string? transaction = null;
                while (!delivered)
                {
                    PublishResponse response = await native.Session.PublishAsync(null, m_acknowledgements,
                        deadline.Token).ConfigureAwait(false);
                    Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                    Assert.That(response.SubscriptionId, Is.EqualTo(m_subscription));
                    m_acknowledgements = response.AvailableSequenceNumbers.ConvertAll(number =>
                        new SubscriptionAcknowledgement { SubscriptionId = m_subscription, SequenceNumber = number });
                    foreach (ExtensionObject notification in response.NotificationMessage.NotificationData)
                    {
                        Assert.That(notification.TryGetValue(out EventNotificationList? list), Is.True);
                        foreach (EventFieldList item in list!.Events)
                        {
                            ArrayOf<Variant> fields = item.EventFields;
                            Assert.That(fields[0].TryGetValue(out NodeId type), Is.True);
                            Assert.That(fields[1].TryGetValue(out NodeId source), Is.True);
                            if (source == m_marker)
                            {
                                Assert.That(type,
                                    Is.EqualTo(native.LocalNodeId(XRegistryObjectTypeIds.GroupUpdatedEventType)));
                                Assert.That(delivered, Is.False);
                                delivered = true;
                                continue;
                            }
                            Assert.That(fields[2].TryGetValue(out DateTimeUtc instant), Is.True);
                            Assert.That(instant, Is.GreaterThan(DateTimeUtc.MinValue));
                            time ??= instant;
                            Assert.That(instant, Is.EqualTo(time.Value));
                            Assert.That(fields[3].TryGetValue(out string subject), Is.True);
                            Assert.That(fields[4].TryGetValue(out string sourceUrl), Is.True);
                            Assert.That(sourceUrl, Is.EqualTo(kEventSourceUrl));
                            Assert.That(expected.Select(e => (native.LocalNodeId(e.Type), e.Source, e.Subject)),
                                Does.Contain((type, source, subject)));
                            string expectedPath = expected.Single(e => native.LocalNodeId(e.Type) == type).Subject;
                            var entity = new Uri(sourceUrl.TrimEnd('/') + subject, UriKind.Absolute);
                            Assert.That(entity.AbsoluteUri, Is.EqualTo(kEventSourceUrl + expectedPath));
                            if (!fields[5].IsNull)
                            {
                                Assert.That(fields[5].TryGetValue(out string txId), Is.True);
                                Assert.That(txId, Is.Not.Null.And.Not.Empty);
                                transaction ??= txId;
                                Assert.That(txId, Is.EqualTo(transaction));
                            }
                            Assert.That(m_fields.ContainsKey(type), Is.False, $"Duplicate event for {subject}");
                            m_fields.Add(type, fields);
                        }
                    }
                }
                Assert.That(m_fields.Keys, Is.EquivalentTo(expected.Select(e => native.LocalNodeId(e.Type))));
                if (transaction is not null)
                {
                    Assert.That(m_transactions.Add(transaction), Is.True, "Transaction reused across operations.");
                }
            }

            public async Task ExpectDocumentUpdateAsync(
                NodeId exactId, NodeId logicalId, ResourceSnapshot exact, CancellationToken ct)
            {
                await ExpectAsync(ct,
                    (XRegistryObjectTypeIds.VersionUpdatedEventType, exactId, exact.Xid),
                    (XRegistryObjectTypeIds.ResourceUpdatedEventType, logicalId, kLogicalXid)).ConfigureAwait(false);
                Assert.That(Epoch(XRegistryObjectTypeIds.VersionUpdatedEventType), Is.EqualTo(exact.Epoch));
                Assert.That(Epoch(XRegistryObjectTypeIds.ResourceUpdatedEventType), Is.EqualTo(exact.Epoch));
            }

            public uint Epoch(ExpandedNodeId type)
            {
                int index = Array.IndexOf(m_epochTypes, type);
                Assert.That(index, Is.GreaterThanOrEqualTo(0));
                Assert.That(m_fields[native.LocalNodeId(type)][7 + index].TryGetValue(out uint epoch), Is.True);
                return epoch;
            }

            public uint CreatedMetaEpoch()
            {
                NodeId type = native.LocalNodeId(XRegistryObjectTypeIds.ResourceCreatedEventType);
                Assert.That(m_fields[type][6].TryGetValue(out uint epoch), Is.True);
                return epoch;
            }

            public async ValueTask DisposeAsync()
            {
                if (m_subscription != 0)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(kOperationTimeout));
                    DeleteSubscriptionsResponse response = await native.Session.DeleteSubscriptionsAsync(
                        null, [m_subscription], cleanup.Token).ConfigureAwait(false);
                    Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                    Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
                }
            }

            private readonly ExpandedNodeId[] m_epochTypes =
            [
                XRegistryObjectTypeIds.VersionCreatedEventType,
                XRegistryObjectTypeIds.VersionUpdatedEventType,
                XRegistryObjectTypeIds.ResourceUpdatedEventType
            ];

            private readonly Dictionary<NodeId, ArrayOf<Variant>> m_fields = [];
            private readonly HashSet<string> m_transactions = new(StringComparer.OrdinalIgnoreCase);
            private ArrayOf<SubscriptionAcknowledgement> m_acknowledgements;
            private AttributesTypeClient? m_labels;
            private NodeId m_marker;
            private uint m_subscription;
            private int m_sequence;
        }
    }
}
