// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    public partial class XRegistryRegistrationNodeManager
    {
        /// <summary>
        /// Retains one selected checkpoint containing every supplied, already authorized local payload
        /// receipt while the host publishes its view. This verifies selection, not authorization.
        /// </summary>
        public async ValueTask<IAsyncDisposable> RetainLocalPayloadsAsync(
            ArrayOf<XRegistryLocalPayloadSelection> receipts,
            CancellationToken cancellationToken = default)
        {
            if (receipts.IsEmpty)
            {
                throw new ArgumentException("At least one admitted payload receipt is required.", nameof(receipts));
            }
            if (m_registrationMount?.LocalPayloadDomain is null ||
                m_stateStore is not IXRegistryPayloadStateStore store)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The mounted Registry does not admit local payloads.");
            }

            using OperationLease operation = BeginOperation(cancellationToken);
            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey, cancellationToken)
                    .ConfigureAwait(false);
                bool selected = false;
                try
                {
                    foreach (XRegistryLocalPayloadSelection receipt in receipts)
                    {
                        if (receipt is null ||
                            !m_mountedPayloads.TryGetValue(receipt.ExactVersion,
                                out XRegistryLocalPayloadSelection? mounted) ||
                            mounted != receipt ||
                            !lease.Checkpoint.TryGetPayload(receipt.ExactVersion, out var payload) ||
                            payload != receipt.Payload ||
                            Find(receipt.ResourceNodeId) is not ResourceState { Versions: { } versions } logical ||
                            Find(receipt.VersionNodeId) is not ResourceState exact ||
                            !ReferenceEquals(exact.Parent, versions) ||
                            !ReferenceEquals(logical.Parent,
                                FindMountedPayloadCollection(receipt.LogicalResource.OwningCollection!)))
                        {
                            throw new ServiceResultException(StatusCodes.BadInvalidState,
                                "The selected checkpoint no longer matches an admitted local payload receipt.");
                        }
                    }
                    selected = true;
                    return lease;
                }
                finally
                {
                    if (!selected)
                    {
                        await lease.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// Durably admits the first immutable Version in an existing mounted Group, or projects the
        /// identical, reauthorized selection from the retained checkpoint after reopen. Does not
        /// create Groups, replace payloads, or bind a mutating UA Method.
        /// </summary>
        public async ValueTask<XRegistryLocalPayloadResult> AdmitLocalPayloadAsync(
            XRegistryLocalPayloadRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (m_registrationMount?.LocalPayloadDomain is not { } domain ||
                m_stateStore is not IXRegistryPayloadStateStore store)
            {
                return new(StatusCodes.BadNotSupported);
            }
            if (request.Collection?.Owner is not { Role: XRegistryEntityRole.Group } groupKey ||
                groupKey.Registry != m_registryKey ||
                string.IsNullOrEmpty(request.SourceIdentity) ||
                string.IsNullOrEmpty(request.ContentType) ||
                request.Content.IsNull)
            {
                return new(StatusCodes.BadInvalidArgument);
            }
            if (request.Content.Length > m_maxResourceBytes)
            {
                return new(StatusCodes.BadRequestTooLarge);
            }
            request = request with { Content = request.Content.Copy() };
            using OperationLease operation = BeginOperation(cancellationToken);
            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey,
                    cancellationToken).ConfigureAwait(false);
                await using ConfiguredAsyncDisposable releaseLease = lease.ConfigureAwait(false);
                XRegistryStateCheckpoint current = lease.Checkpoint;
                XRegistryLocalPayloadGrant? grant = await domain.AuthorizeAsync(current.Revision, request,
                    cancellationToken).ConfigureAwait(false);
                if (grant is null ||
                    string.IsNullOrEmpty(grant.SourceAuthorityKey) ||
                    string.IsNullOrEmpty(grant.ViewKey))
                {
                    return new(StatusCodes.BadUserAccessDenied);
                }
                if (FindMountedPayloadCollection(request.Collection) is not { Parent: GroupState group } collection)
                {
                    return new(StatusCodes.BadNotFound);
                }
                var allocations = new List<XRegistryCollectionAssignments>();
                XRegistryCollectionAssignments? resources = null;
                bool groupRetained = false;
                foreach (XRegistryCollectionAssignments table in current.AllocationCollections)
                {
                    if (table.Collection == request.Collection)
                    {
                        resources = table;
                        continue;
                    }
                    allocations.Add(table);
                    if (table.Collection == groupKey.OwningCollection)
                    {
                        foreach (XRegistrySourceAssignment row in table.Assignments)
                        {
                            groupRetained |= row.Identifier == groupKey.Identifier;
                        }
                    }
                }
                if (resources is null || !groupRetained)
                {
                    return new(StatusCodes.BadInvalidState);
                }

                string? assigned = resources.FindIdentifier(grant.SourceAuthorityKey);
                string identifier = assigned ?? resources.AllocateIdentifier(request.SourceIdentity, string.Empty);
                var logical = XRegistryEntityKey.CreateResource(request.Collection, identifier);
                var exact = XRegistryEntityKey.CreateVersion(logical, "1");
                var digest = ByteString.From(XRegistryCheckpointCodec.Hash(request.Content.Span));
                XRegistryResourcePlacement placement = domain.GetPlacement(request.Collection);
                if (placement.Collection != request.Collection ||
                    placement.LogicalRole != XRegistryEntityRole.LogicalResource)
                {
                    return new(StatusCodes.BadConfigurationError);
                }

                XRegistryStateDecision? decision = null;
                if (current.TryGetPayload(exact, out XRegistryPayloadReference? retained))
                {
                    if (assigned is null ||
                        retained.Length != request.Content.Length ||
                        retained.Sha256 != digest ||
                        !domain.MatchesManifest(current, request, retained))
                    {
                        return new(StatusCodes.BadNodeIdExists);
                    }
                }
                else
                {
                    if (HasChildNamed(collection, identifier))
                    {
                        return new(StatusCodes.BadBrowseNameDuplicated);
                    }
                    allocations.Add(assigned is null ? resources.Add(grant.SourceAuthorityKey, identifier) : resources);
                    var payload = new XRegistryPayloadReference(exact,
                        "local-" + Guid.NewGuid().ToString("N"), request.Content.Length, digest);
                    var revision = new XRegistryStateRevision(m_registryKey,
                        checked(current.Revision.Number + 1), Guid.NewGuid());
                    var candidate = new XRegistryStateCheckpoint(revision,
                        domain.ComposeManifest(current, request, payload),
                        [.. current.Payloads.Span, payload], [.. allocations]);
                    var publication = new XRegistryStatePublication(
                        new XRegistryStateView(current.Revision, grant.ViewKey), candidate);
                    bool authorizationChanged = false;
                    try
                    {
                        decision = publication.ConfirmDecision(await store.PublishWithPayloadAsync(
                            publication, exact, request.Content, ReauthorizeAsync, cancellationToken)
                            .ConfigureAwait(false));
                    }
                    catch (Exception e) when (
                        e is IOException or UnauthorizedAccessException or OperationCanceledException)
                    {
                        decision = XRegistryStateDecision.Indeterminate(revision);
                    }
                    if (decision.Disposition != XRegistryStateDisposition.Durable)
                    {
                        return new(
                            authorizationChanged && decision.Disposition == XRegistryStateDisposition.NotPublished
                                ? StatusCodes.BadUserAccessDenied : StatusCodes.BadInvalidState, decision);
                    }

                    async ValueTask<string?> ReauthorizeAsync(XRegistryStateCheckpoint checkpoint, CancellationToken ct)
                    {
                        XRegistryLocalPayloadGrant? verified = await domain.AuthorizeAsync(checkpoint.Revision,
                            request, ct).ConfigureAwait(false);
                        authorizationChanged = verified != grant;
                        return authorizationChanged ? null : grant.ViewKey;
                    }
                }

                try
                {
                    if (decision is not null)
                    {
                        IXRegistryStateRevisionLease selected = await store.CaptureAsync(
                            m_registryKey, cancellationToken).ConfigureAwait(false);
                        await using ConfiguredAsyncDisposable releaseSelected = selected.ConfigureAwait(false);
                        if (decision.CommittedCheckpoint is not { } committed ||
                            !committed.Matches(selected.Checkpoint) ||
                            !selected.Checkpoint.TryGetPayload(exact, out retained))
                        {
                            return new(StatusCodes.BadInvalidState, decision);
                        }
                    }
                    if (retained is null)
                    {
                        return new(StatusCodes.BadInvalidState, decision);
                    }
                    XRegistryLocalPayloadSelection result = await PlaceLocalPayloadAsync(store.PayloadStore, domain,
                        request, retained, placement, group, collection, cancellationToken).ConfigureAwait(false);
                    return new(StatusCodes.Good, decision, result);
                }
                catch (OperationCanceledException) when (decision is not null)
                {
                    return new(StatusCodes.BadRequestCancelledByClient, decision);
                }
                catch (ServiceResultException e)
                {
                    return new(e.StatusCode, decision);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException)
                {
                    return new(StatusCodes.BadInternalError, decision);
                }
            }
        }

        private ResourceCollectionState? FindMountedPayloadCollection(XRegistryCollectionKey key)
        {
            if (key.Owner.OwningCollection is not { } groupKey ||
                FindMountedGroupCollection(groupKey) is not GroupCollectionState { Parent: RegistryState registry }
                    groupCollection)
            {
                return null;
            }
            var groupName = new QualifiedName(key.Owner.Identifier,
                (ushort)SystemContext.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri));
            var resourceName = new QualifiedName(key.Name, registry.BrowseName.NamespaceIndex);
            return groupCollection.FindChild(SystemContext, groupName) is GroupState group &&
                ReferenceEquals(group.Parent, groupCollection) &&
                group.BrowseName == groupName &&
                group.Xid?.Value == key.Owner.Xid &&
                ReferenceEquals(Find(group.NodeId), group) &&
                group.FindChild(SystemContext, resourceName) is ResourceCollectionState resources &&
                ReferenceEquals(resources.Parent, group) &&
                resources.BrowseName == resourceName &&
                resources.CollectionName?.Value == key.Name &&
                ReferenceEquals(Find(resources.NodeId), resources)
                ? resources
                : null;
        }

        private async ValueTask<XRegistryLocalPayloadSelection> PlaceLocalPayloadAsync(
            IXRegistryResourceStore store,
            IXRegistryLocalPayloadDomain domain,
            XRegistryLocalPayloadRequest request,
            XRegistryPayloadReference payload,
            XRegistryResourcePlacement placement,
            GroupState group,
            ResourceCollectionState collection,
            CancellationToken ct)
        {
            XRegistryEntityKey exact = payload.Version;
            if (m_mountedPayloads.TryGetValue(exact, out XRegistryLocalPayloadSelection? existing))
            {
                if (Find(existing.ResourceNodeId) is ResourceState mounted &&
                    ReferenceEquals(mounted.Parent, collection) &&
                    Find(existing.VersionNodeId) is ResourceState version &&
                    ReferenceEquals(version.Parent, mounted.Versions))
                {
                    return existing;
                }
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "The committed asset projection no longer belongs to the collection.");
            }
            XRegistryEntityKey logicalKey = exact.Parent!;
            NodeId logicalId = MountedEntityNodeId(logicalKey);
            NodeId exactId = MountedEntityNodeId(exact);
            NodeId versionsId = MountedEntityNodeId(logicalKey, "/versions");
            if (Find(logicalId) is not null || Find(exactId) is not null || Find(versionsId) is not null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdExists, "A local payload NodeId is already in use.");
            }
            ByteString bytes = await store.ReadAsync(payload.ResourceStoreKey, 0, checked((int)payload.Length), ct)
                .ConfigureAwait(false);
            if (bytes.IsNull ||
                bytes.Length != payload.Length ||
                !payload.Sha256.Span.SequenceEqual(XRegistryCheckpointCodec.Hash(bytes.Span)))
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "The committed asset bytes are unavailable.");
            }

            var projection = new XRegistryResourceProjection(SystemContext, m_registry!, m_registryKey, group,
                request.Collection.Owner, PredefinedNodes);
            ResourceState logical = MakeFile(collection);
            XRegistryResourceProjection.Payload result = projection.AddPayload(
                placement, logicalKey, collection, logical, logicalId, versionsId, [new(exact, exactId)], exact,
                node => domain.CreateVersions(SystemContext, node), MakeFile);
            bool published = false;
            try
            {
                if (result.ResolveExisting(XRegistryVersionSelection.ForExact(logicalKey, exact.Identifier),
                    out ResourceState? version) != StatusCodes.Good ||
                    version is null ||
                    version.NodeId != exactId)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState, "The exact asset Version is absent.");
                }
                await AddressSpace.AddNodeAsync(logical, ct).ConfigureAwait(false);
                published = true;
            }
            finally
            {
                if (!published)
                {
                    collection.RemoveChild(logical);
                    ScheduleNodeDeletionLocked(logical);
                }
            }
            var selection = new XRegistryLocalPayloadSelection(logicalKey, logicalId, payload, exactId);
            m_mountedPayloads.Add(exact, selection);
            return selection;

            ResourceState MakeFile(NodeState parent)
            {
                ResourceState file = domain.CreateResource(SystemContext, parent, request, payload, bytes);
                if (file.GetType() == typeof(ResourceState) ||
                    file.Writable?.Value != false ||
                    file.UserWritable?.Value != false ||
                    ((MethodState?)file.Open)?.OnCall is null ||
                    ((MethodState?)file.Read)?.OnCall is null)
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        "The domain must bind a generated read-only asset File.");
                }
                file.AddContentType(SystemContext).ContentType!.Value = request.ContentType;
                return file;
            }
        }

        private readonly Dictionary<XRegistryEntityKey, XRegistryLocalPayloadSelection> m_mountedPayloads = [];
    }
}
