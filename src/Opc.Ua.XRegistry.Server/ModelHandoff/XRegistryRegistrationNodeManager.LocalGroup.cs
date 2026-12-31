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
        /// Durably admits an initial Group through the mounted domain, or projects the identical
        /// reauthorized definition from a retained checkpoint. Does not expose a wire mutation.
        /// </summary>
        public async ValueTask<XRegistryLocalGroupResult> AdmitLocalGroupAsync(
            XRegistryLocalGroupRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (m_registrationMount?.LocalGroupDomain is not { } domain || m_stateStore is not { } store)
            {
                return new(StatusCodes.BadNotSupported);
            }
            if (request.Collection?.Owner != m_registryKey || string.IsNullOrEmpty(request.SourceIdentity))
            {
                return new(StatusCodes.BadInvalidArgument);
            }

            using OperationLease operation = BeginOperation(cancellationToken);
            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey, cancellationToken)
                    .ConfigureAwait(false);
                await using ConfiguredAsyncDisposable releaseLease = lease.ConfigureAwait(false);
                XRegistryStateCheckpoint current = lease.Checkpoint;
                XRegistryLocalGroupGrant? grant = await domain.AuthorizeAsync(current.Revision, request,
                    cancellationToken).ConfigureAwait(false);
                if (grant is null ||
                    string.IsNullOrEmpty(grant.SourceAuthorityKey) ||
                    string.IsNullOrEmpty(grant.ViewKey))
                {
                    return new(StatusCodes.BadUserAccessDenied);
                }
                if (FindMountedGroupCollection(request.Collection) is not { } groups)
                {
                    return new(StatusCodes.BadNotFound);
                }
                var allocations = new List<XRegistryCollectionAssignments>();
                var retained = new HashSet<XRegistryCollectionKey>();
                XRegistryCollectionAssignments? table = null;
                foreach (XRegistryCollectionAssignments collection in current.AllocationCollections)
                {
                    if (collection.Collection == request.Collection)
                    {
                        table = collection;
                    }
                    else
                    {
                        allocations.Add(collection);
                        retained.Add(collection.Collection);
                    }
                }
                if (table is null)
                {
                    return new(StatusCodes.BadInvalidState);
                }

                string? assigned = table.FindIdentifier(grant.SourceAuthorityKey);
                string identifier = assigned ?? table.AllocateIdentifier(request.SourceIdentity, string.Empty);
                var groupKey = XRegistryEntityKey.CreateGroup(request.Collection, identifier);
                XRegistryLocalGroupPlacement placement = domain.GetPlacement(request.Collection);
                var resources = new XRegistryCollectionKey[placement.ResourceCollections.Count];
                var distinct = new HashSet<XRegistryCollectionKey>();
                for (int i = 0; i < resources.Length; i++)
                {
                    resources[i] = XRegistryCollectionKey.ForResources(groupKey, placement.ResourceCollections[i].Name);
                    if (!distinct.Add(resources[i]))
                    {
                        return new(StatusCodes.BadConfigurationError);
                    }
                    if (retained.Contains(resources[i]) != (assigned is not null))
                    {
                        return new(StatusCodes.BadInvalidState);
                    }
                }

                NodeId groupType = RequireRegistrationType(placement.GroupType, ObjectTypeIds.GroupType);
                XRegistryStateDecision? decision = null;
                if (assigned is not null)
                {
                    if (!domain.MatchesManifest(current, request, groupKey))
                    {
                        return new(StatusCodes.BadNodeIdExists);
                    }
                }
                else
                {
                    if (HasChildNamed(groups, identifier) || Find(MountedEntityNodeId(groupKey)) is not null)
                    {
                        return new(StatusCodes.BadBrowseNameDuplicated);
                    }
                    allocations.Add(table.Add(grant.SourceAuthorityKey, identifier));
                    foreach (XRegistryCollectionKey resourceCollection in resources)
                    {
                        allocations.Add(new XRegistryCollectionAssignments(resourceCollection, []));
                    }
                    var revision = new XRegistryStateRevision(m_registryKey,
                        checked(current.Revision.Number + 1), Guid.NewGuid());
                    var candidate = new XRegistryStateCheckpoint(revision,
                        domain.ComposeManifest(current, request, groupKey), current.Payloads, [.. allocations]);
                    if (!domain.MatchesManifest(candidate, request, groupKey))
                    {
                        return new(StatusCodes.BadConfigurationError);
                    }
                    var publication = new XRegistryStatePublication(
                        new XRegistryStateView(current.Revision, grant.ViewKey), candidate);
                    bool authorizationChanged = false;
                    try
                    {
                        decision = publication.ConfirmDecision(await store.PublishAsync(
                            publication, ReauthorizeAsync, cancellationToken).ConfigureAwait(false));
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
                        XRegistryLocalGroupGrant? verified = await domain.AuthorizeAsync(
                            checkpoint.Revision, request, ct)
                            .ConfigureAwait(false);
                        authorizationChanged = verified != grant;
                        return authorizationChanged ? null : grant.ViewKey;
                    }
                }

                try
                {
                    if (decision is not null)
                    {
                        IXRegistryStateRevisionLease selected = await store.CaptureAsync(m_registryKey,
                            cancellationToken).ConfigureAwait(false);
                        await using ConfiguredAsyncDisposable releaseSelected = selected.ConfigureAwait(false);
                        if (decision.CommittedCheckpoint is not { } committed ||
                            !committed.Matches(selected.Checkpoint))
                        {
                            return new(StatusCodes.BadInvalidState, decision);
                        }
                    }
                    XRegistryLocalGroupSelection selection = await PlaceMountedGroupAsync(
                        domain, request, groups, groupKey, groupType, placement, resources, cancellationToken)
                        .ConfigureAwait(false);
                    return new(StatusCodes.Good, decision, selection);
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

        private async ValueTask<XRegistryLocalGroupSelection> PlaceMountedGroupAsync(
            IXRegistryLocalGroupDomain domain,
            XRegistryLocalGroupRequest request,
            GroupCollectionState groups,
            XRegistryEntityKey key,
            NodeId groupType,
            XRegistryLocalGroupPlacement placement,
            ArrayOf<XRegistryCollectionKey> resources,
            CancellationToken ct)
        {
            NodeId id = MountedEntityNodeId(key);
            if (m_mountedGroupSelections.TryGetValue(key, out XRegistryLocalGroupSelection? existing))
            {
                if (Find(id) is GroupState existingGroup &&
                    ReferenceEquals(existingGroup.Parent, groups) &&
                    existingGroup.TypeDefinitionId == groupType &&
                    existingGroup.Xid?.Value == key.Xid &&
                    existing.ResourceCollections.Span.SequenceEqual(resources.Span))
                {
                    foreach (XRegistryCollectionKey resourceCollection in resources)
                    {
                        if (FindMountedPayloadCollection(resourceCollection) is not { } resource ||
                            !ReferenceEquals(resource.Parent, existingGroup))
                        {
                            throw new ServiceResultException(StatusCodes.BadInvalidState,
                                "A retained Resource collection no longer belongs to the mounted Group.");
                        }
                    }
                    return existing;
                }
                throw new ServiceResultException(StatusCodes.BadInvalidState,
                    "The committed Group projection no longer matches the mounted collection.");
            }
            if (Find(id) is not null || HasChildNamed(groups, key.Identifier))
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdExists,
                    "The committed Group identity is already in use.");
            }
            GroupState group = domain.CreateGroup(SystemContext, groups, request);
            if (group.GetType() == typeof(GroupState) ||
                group.TypeDefinitionId != groupType ||
                (!group.NodeId.IsNull && ReferenceEquals(Find(group.NodeId), group)))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The domain must supply the generated Group type declared for its mounted collection.");
            }
            var children = new List<BaseInstanceState>();
            group.GetChildren(SystemContext, children);
            int resourceCount = 0;
            foreach (BaseInstanceState child in children)
            {
                if (child is ResourceCollectionState)
                {
                    resourceCount++;
                }
            }
            if (resourceCount != resources.Count)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The generated Group does not expose the Model's Resource collections.");
            }
            foreach ((string name, ExpandedNodeId type) in placement.ResourceCollections)
            {
                var browseName = new QualifiedName(name, groups.BrowseName.NamespaceIndex);
                NodeId expectedType = RequireRegistrationType(type, ObjectTypeIds.ResourceCollectionType);
                if (group.FindChild(SystemContext, browseName) is not ResourceCollectionState resource ||
                    !ReferenceEquals(resource.Parent, group) ||
                    resource.ReferenceTypeId != ReferenceTypeIds.Organizes ||
                    resource.BrowseName != browseName ||
                    resource.CollectionName?.Value != name ||
                    resource.TypeDefinitionId != expectedType)
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        $"The generated Group has no owned Resource collection '{browseName}'.");
                }
            }

            var projection = new XRegistryGroupProjection(SystemContext, m_registry!, m_registryKey);
            projection.AddGroup(key, groups, group, id, new LocalizedText(request.SourceIdentity));
            bool published = false;
            try
            {
                await AddressSpace.AddNodeAsync(group, ct).ConfigureAwait(false);
                published = true;
            }
            finally
            {
                if (!published)
                {
                    groups.RemoveChild(group);
                    ScheduleNodeDeletionLocked(group);
                }
            }
            var selection = new XRegistryLocalGroupSelection(key, id, resources);
            m_mountedGroupSelections.Add(key, selection);
            return selection;
        }

        private readonly Dictionary<XRegistryEntityKey, XRegistryLocalGroupSelection> m_mountedGroupSelections = [];
    }
}
