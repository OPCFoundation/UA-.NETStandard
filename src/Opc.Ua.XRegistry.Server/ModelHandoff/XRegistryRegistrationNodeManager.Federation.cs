// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    public partial class XRegistryRegistrationNodeManager : IXRegistryFederationProxyOwner
    {
        /// <inheritdoc/>
        /// <exception cref="ArgumentNullException">The request is null.</exception>
        public ValueTask<XRegistryProxyAdmissionResult> AdmitFederationProxyAsync(
            XRegistryProxyAdmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            return PublishProxyBindingAsync(request, relocation: false, cancellationToken);
        }

        /// <inheritdoc/>
        /// <exception cref="ArgumentNullException">The request is null.</exception>
        public ValueTask<XRegistryProxyAdmissionResult> RelocateFederationProxyAsync(
            XRegistryProxyAdmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            return PublishProxyBindingAsync(request, relocation: true, cancellationToken);
        }

        private async ValueTask<XRegistryProxyAdmissionResult> PublishProxyBindingAsync(
            XRegistryProxyAdmissionRequest request,
            bool relocation,
            CancellationToken cancellationToken)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            IXRegistryStateStore? store = m_stateStore;
            IXRegistryFederationAdmissionPolicy? policy = m_admissionPolicy;
            if (m_registrationMount is not null || store is null || policy is null)
            {
                return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadNotSupported);
            }
            if (!IsEntityIdentifier(request.GroupId) || !IsEntityIdentifier(request.ResourceId))
            {
                return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidArgument);
            }

            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!m_addressSpaceReady || m_registry is null || m_groupCollection is null)
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                if (!m_groups.TryGetValue(request.GroupId, out GroupState? group))
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadNotFound);
                }
                var groupKey = XRegistryEntityKey.CreateGroup(StandaloneGroupsKey, request.GroupId);
                var resources = XRegistryCollectionKey.ForResources(groupKey, m_resourcesAttributeName);
                if (FindResourceCollection(group, resources) is not { } collection)
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                var key = XRegistryEntityKey.CreateResource(resources, request.ResourceId);
                bool admitted = m_federationProxies.TryGetValue(key, out FederationProxy? existing);
                if (relocation != admitted ||
                    (existing is not null && !SameBinding(existing.Request, request)))
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                if (!relocation &&
                    (m_logicalResources.ContainsKey(new ResourceIdentityKey(group.NodeId,
                        request.ResourceId)) ||
                        HasChildNamed(collection, request.ResourceId)))
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadBrowseNameDuplicated);
                }

                XRegistryStateDecision decision;
                IXRegistryStateRevisionLease lease = await store.CaptureAsync(
                    m_registryKey, cancellationToken).ConfigureAwait(false);
                try
                {
                    XRegistryStateCheckpoint current = lease.Checkpoint;
                    if (!TryReadBindings(policy, current, out ArrayOf<XRegistryProxyBinding> durable))
                    {
                        return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                    }
                    XRegistryProxyBinding? recorded = FindBinding(durable, key);
                    string authorityKey = policy.GetSourceAuthorityKey(
                        new XRegistryProxyAdmission(key, request, relocation));
                    if (string.IsNullOrEmpty(authorityKey))
                    {
                        return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidArgument);
                    }
                    var binding = new XRegistryProxyBinding(
                        key, request.Target, request.EndpointUrl, request.Format, authorityKey);
                    // Startup verifies the configured locator, not a replacement for the durable one.
                    if ((relocation && (recorded is null || !recorded.HasSameIdentity(binding))) ||
                        (!relocation && recorded is not null && !recorded.Matches(binding)))
                    {
                        return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                    }
                    bool restoration = !relocation && recorded is not null;
                    var admission = new XRegistryProxyAdmission(key, request, relocation, restoration);
                    string? viewKey = await policy.AuthorizeAsync(current.Revision, admission, cancellationToken)
                        .ConfigureAwait(false);
                    if (viewKey is null)
                    {
                        return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadUserAccessDenied);
                    }
                    StatusCode refusal = AssignIdentifier(
                        current, key.OwningCollection!, authorityKey, request.ResourceId,
                        out ArrayOf<XRegistryCollectionAssignments> allocations);
                    if (StatusCode.IsBad(refusal))
                    {
                        return XRegistryProxyAdmissionResult.Denied(refusal);
                    }
                    if (restoration || (relocation && recorded!.Matches(binding)))
                    {
                        // The exact binding is already durable in the selected checkpoint; nothing to publish.
                        decision = XRegistryStateDecision.Durable(current);
                    }
                    else
                    {
                        var candidate = new XRegistryStateCheckpoint(
                            new XRegistryStateRevision(m_registryKey, current.Revision.Number + 1, Guid.NewGuid()),
                            policy.ComposeManifest(current, binding),
                            current.Payloads,
                            allocations);
                        if (!PersistsBinding(policy, candidate, durable, binding) ||
                            !GroupRecordsUnchanged(current, candidate))
                        {
                            return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                        }
                        var publication = new XRegistryStatePublication(
                            new XRegistryStateView(current.Revision, viewKey), candidate);
                        try
                        {
                            decision = publication.ConfirmDecision(await store.PublishAsync(
                                publication,
                                (selected, ct) => policy.AuthorizeAsync(selected.Revision, admission, ct),
                                cancellationToken).ConfigureAwait(false));
                        }
                        catch (Exception e) when (e is not ArgumentException)
                        {
                            // Publication may have crossed its durable boundary; never report a refusal.
                            decision = XRegistryStateDecision.Indeterminate(candidate.Revision);
                        }
                    }
                }
                finally
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }

                switch (decision.Disposition)
                {
                    case XRegistryStateDisposition.NotPublished:
                        return new XRegistryProxyAdmissionResult(
                            XRegistryProxyAdmissionStatus.Denied, StatusCodes.BadInvalidState, decision, key);
                    case XRegistryStateDisposition.Durable:
                        break;
                    default:
                        return new XRegistryProxyAdmissionResult(
                            XRegistryProxyAdmissionStatus.Indeterminate, StatusCodes.BadInvalidState, decision, key);
                }
                // The ExternalReference is projected through this owner's ServerArray; a caller's table may differ.
                Context.ServerUris.GetIndexOrAppend(request.Target.ServerUri);
                try
                {
                    NodeId nodeId = relocation
                        ? await ApplyProxyLocatorLockedAsync(existing!, request, cancellationToken)
                            .ConfigureAwait(false)
                        : await PlaceProxyLocked(group, collection, key, request, cancellationToken)
                            .ConfigureAwait(false);
                    return new XRegistryProxyAdmissionResult(
                        XRegistryProxyAdmissionStatus.Admitted, StatusCodes.Good, decision, key, nodeId);
                }
                catch (Exception e) when (e is ServiceResultException or ArgumentException or
                    InvalidOperationException)
                {
                    return new XRegistryProxyAdmissionResult(
                        XRegistryProxyAdmissionStatus.DurableNotProjected, StatusCodes.BadInternalError, decision, key);
                }
            }
        }

        /// <summary>
        /// Reads the typed Proxy bindings of the selected durable checkpoint. Each binding is checked
        /// against this Registry's collections and its retained identifier assignment. The bindings are
        /// evidence for remote re-verification only; none is placed or eligible for publication until
        /// <see cref="RestoreFederationProxyAsync"/> re-verifies and re-authorizes it.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// No state store or admission policy is configured (<c>BadNotSupported</c>), or the selected
        /// bindings cannot be read or contradict the retained assignments (<c>BadInvalidState</c>).
        /// </exception>
        public async ValueTask<ArrayOf<XRegistryProxyBinding>> ReadFederationProxyBindingsAsync(
            CancellationToken cancellationToken = default)
        {
            IXRegistryStateStore store = m_stateStore ??
                throw new ServiceResultException(StatusCodes.BadNotSupported, "No Registry state store.");
            IXRegistryFederationAdmissionPolicy policy = m_admissionPolicy ??
                throw new ServiceResultException(StatusCodes.BadNotSupported, "No federation admission policy.");
            IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                return ReadVerifiedBindings(policy, lease.Checkpoint);
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Re-exposes a durable Proxy binding after restart. The exact binding must be selected durable state
        /// before any remote contact; then the verifier must re-verify the remote logical Resource through
        /// the recorded locator, and the policy must authorize the current revision. A failed re-verification
        /// returns <see cref="XRegistryProxyAdmissionStatus.NotVerified"/> and places nothing. No revision is
        /// published.
        /// </summary>
        /// <param name="binding">A binding returned by <see cref="ReadFederationProxyBindingsAsync"/>.</param>
        /// <param name="verifier">The provider over an independently trusted connection.</param>
        /// <param name="cancellationToken">Cancels the attempt.</param>
        /// <exception cref="ArgumentNullException">The binding or verifier is null.</exception>
        public async ValueTask<XRegistryProxyAdmissionResult> RestoreFederationProxyAsync(
            XRegistryProxyBinding binding,
            IXRegistryFederationProvider verifier,
            CancellationToken cancellationToken = default)
        {
            if (binding is null)
            {
                throw new ArgumentNullException(nameof(binding));
            }
            if (verifier is null)
            {
                throw new ArgumentNullException(nameof(verifier));
            }
            IXRegistryStateStore? store = m_stateStore;
            IXRegistryFederationAdmissionPolicy? policy = m_admissionPolicy;
            if (store is null || policy is null)
            {
                return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadNotSupported);
            }
            XRegistryEntityKey key = binding.Proxy;
            if (await SelectBindingAsync(store, policy, binding, cancellationToken).ConfigureAwait(false) is null)
            {
                return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
            }
            try
            {
                await verifier.VerifyLogicalResourceAsync(binding.Target, binding.EndpointUrl, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException e)
            {
                return new XRegistryProxyAdmissionResult(
                    XRegistryProxyAdmissionStatus.NotVerified,
                    StatusCode.IsBad(e.StatusCode) ? e.StatusCode : StatusCodes.BadInvalidState,
                    proxy: key);
            }
            cancellationToken.ThrowIfCancellationRequested();

            var request = new XRegistryProxyAdmissionRequest(
                binding.Target, binding.EndpointUrl, key.Parent!.Identifier, key.Identifier, binding.Format);
            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!m_addressSpaceReady || m_registry is null || m_groupCollection is null)
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                if (key.Parent.OwningCollection != m_groupsKey ||
                    !m_groups.TryGetValue(request.GroupId, out GroupState? group))
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadNotFound);
                }
                if (FindResourceCollection(group, key.OwningCollection!) is not { } collection ||
                    m_federationProxies.ContainsKey(key))
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                if (m_logicalResources.ContainsKey(new ResourceIdentityKey(group.NodeId, key.Identifier)) ||
                    HasChildNamed(collection, key.Identifier))
                {
                    return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadBrowseNameDuplicated);
                }
                IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey, cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    XRegistryStateCheckpoint current = lease.Checkpoint;
                    if (!TrySelectBinding(policy, current, binding))
                    {
                        return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadInvalidState);
                    }
                    var admission = new XRegistryProxyAdmission(key, request, relocation: false, restoration: true);
                    if (await policy.AuthorizeAsync(current.Revision, admission, cancellationToken)
                        .ConfigureAwait(false) is null)
                    {
                        return XRegistryProxyAdmissionResult.Denied(StatusCodes.BadUserAccessDenied);
                    }
                    Context.ServerUris.GetIndexOrAppend(binding.Target.ServerUri);
                    var decision = XRegistryStateDecision.Durable(current);
                    try
                    {
                        NodeId nodeId = await PlaceProxyLocked(group, collection, key, request, cancellationToken)
                            .ConfigureAwait(false);
                        return new XRegistryProxyAdmissionResult(
                            XRegistryProxyAdmissionStatus.Admitted, StatusCodes.Good, decision, key, nodeId);
                    }
                    catch (Exception e) when (e is ServiceResultException or ArgumentException or
                        InvalidOperationException)
                    {
                        return new XRegistryProxyAdmissionResult(
                            XRegistryProxyAdmissionStatus.DurableNotProjected,
                            StatusCodes.BadInternalError,
                            decision,
                            key);
                    }
                }
                finally
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private async ValueTask<XRegistryProxyBinding?> SelectBindingAsync(
            IXRegistryStateStore store,
            IXRegistryFederationAdmissionPolicy policy,
            XRegistryProxyBinding binding,
            CancellationToken cancellationToken)
        {
            IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                return TrySelectBinding(policy, lease.Checkpoint, binding) ? binding : null;
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }

        private bool TrySelectBinding(
            IXRegistryFederationAdmissionPolicy policy,
            XRegistryStateCheckpoint checkpoint,
            XRegistryProxyBinding binding)
        {
            try
            {
                return FindBinding(ReadVerifiedBindings(policy, checkpoint), binding.Proxy) is { } recorded &&
                    recorded.Matches(binding);
            }
            catch (ServiceResultException)
            {
                return false;
            }
        }

        private ArrayOf<XRegistryProxyBinding> ReadVerifiedBindings(
            IXRegistryFederationAdmissionPolicy policy,
            XRegistryStateCheckpoint checkpoint)
        {
            if (!TryReadBindings(policy, checkpoint, out ArrayOf<XRegistryProxyBinding> bindings))
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "The selected Proxy bindings cannot be read.");
            }
            foreach (XRegistryProxyBinding binding in bindings)
            {
                XRegistryEntityKey proxy = binding.Proxy;
                if (proxy.Registry != m_registryKey ||
                    proxy.Parent!.OwningCollection != m_groupsKey ||
                    !string.Equals(proxy.OwningCollection!.Name, m_resourcesAttributeName, StringComparison.Ordinal) ||
                    !string.Equals(
                        FindAssignment(checkpoint, proxy.OwningCollection, binding.AuthorityKey),
                        proxy.Identifier,
                        StringComparison.Ordinal))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState, "A Proxy binding contradicts the retained assignments.");
                }
            }
            return bindings;
        }

        private static bool TryReadBindings(
            IXRegistryFederationAdmissionPolicy policy,
            XRegistryStateCheckpoint checkpoint,
            out ArrayOf<XRegistryProxyBinding> bindings)
        {
            try
            {
                bindings = policy.ReadProxyBindings(checkpoint);
                return !bindings.IsNull;
            }
            catch (Exception)
            {
                // Unreadable owner state is never treated as an empty binding set.
                bindings = default;
                return false;
            }
        }

        private static bool PersistsBinding(
            IXRegistryFederationAdmissionPolicy policy,
            XRegistryStateCheckpoint candidate,
            ArrayOf<XRegistryProxyBinding> durable,
            XRegistryProxyBinding binding)
        {
            if (!TryReadBindings(policy, candidate, out ArrayOf<XRegistryProxyBinding> next) ||
                FindBinding(next, binding.Proxy) is not { } written ||
                !written.Matches(binding))
            {
                return false;
            }
            int retained = 0;
            foreach (XRegistryProxyBinding previous in durable)
            {
                if (previous.Proxy == binding.Proxy)
                {
                    continue;
                }
                if (FindBinding(next, previous.Proxy) is not { } kept || !kept.Matches(previous))
                {
                    return false;
                }
                retained++;
            }
            return next.Count == retained + 1;
        }

        private static XRegistryProxyBinding? FindBinding(
            ArrayOf<XRegistryProxyBinding> bindings,
            XRegistryEntityKey proxy)
        {
            foreach (XRegistryProxyBinding binding in bindings)
            {
                if (binding is not null && binding.Proxy == proxy)
                {
                    return binding;
                }
            }
            return null;
        }

        private static string? FindAssignment(
            XRegistryStateCheckpoint checkpoint,
            XRegistryCollectionKey collection,
            string authorityKey)
        {
            foreach (XRegistryCollectionAssignments assignments in checkpoint.AllocationCollections)
            {
                if (assignments.Collection == collection)
                {
                    return assignments.FindIdentifier(authorityKey);
                }
            }
            return null;
        }

        private async ValueTask<NodeId> PlaceProxyLocked(
            GroupState group,
            ResourceCollectionState collection,
            XRegistryEntityKey key,
            XRegistryProxyAdmissionRequest request,
            CancellationToken cancellationToken)
        {
            XRegistryFederationTarget target = request.Target;
            ResourceState proxy = SystemContext.CreateInstanceOfResourceType(collection);
            proxy.TypeDefinitionId = m_resourceType;
            proxy.DisplayName = new LocalizedText(request.ResourceId);
            proxy.AddExternalReference(SystemContext)
                .AddOriginRegistry(SystemContext)
                .AddResourceUrl(SystemContext)
                .AddFormat(SystemContext);
            proxy.ExternalReference!.Value = ProxyExternalReference(target);
            proxy.ExternalReference.ValueSource = VariableValueSource.Callback(
                (NodeCallbackContext context, BaseVariableState node, ref Variant value) =>
                {
                    value = new Variant(ProxyExternalReference(target));
                    return ServiceResult.Good;
                },
                null);
            proxy.OriginRegistry!.Value = target.OriginRegistry;
            proxy.OriginRegistry.AccessLevel = AccessLevels.CurrentRead;
            proxy.OriginRegistry.UserAccessLevel = AccessLevels.CurrentRead;
            proxy.ResourceUrl!.Value = request.EndpointUrl;
            proxy.Format!.Value = request.Format;

            var projection = new XRegistryResourceProjection(
                SystemContext, m_registry!, m_registryKey, group,
                XRegistryEntityKey.CreateGroup(StandaloneGroupsKey, request.GroupId), PredefinedNodes);
            projection.AddProxy(key, collection, proxy, NextInstanceId(), StandaloneModel.ResourceType);
            bool published = false;
            try
            {
                await AddressSpace.AddNodeAsync(proxy, cancellationToken).ConfigureAwait(false);
                published = true;
            }
            finally
            {
                if (!published)
                {
                    collection.RemoveChild(proxy);
                    ScheduleNodeDeletionLocked(proxy);
                }
            }
            m_federationProxies.Add(key, new FederationProxy(proxy, request));
            return proxy.NodeId;
        }

        private async ValueTask<NodeId> ApplyProxyLocatorLockedAsync(
            FederationProxy existing,
            XRegistryProxyAdmissionRequest request,
            CancellationToken cancellationToken)
        {
            existing.Node.ResourceUrl!.Value = request.EndpointUrl;
            await existing.Node.ResourceUrl.ClearChangeMasksAsync(SystemContext, false, cancellationToken)
                .ConfigureAwait(false);
            existing.Request = request;
            return existing.Node.NodeId;
        }

        private ExpandedNodeId ProxyExternalReference(XRegistryFederationTarget target)
        {
            int index = Context.ServerUris.GetIndex(target.ServerUri);
            if (index < 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadServerUriInvalid, "The trusted federation application is absent from ServerArray.");
            }
            return target.ResourceNodeId.WithServerIndex((uint)index);
        }

        private static StatusCode AssignIdentifier(
            XRegistryStateCheckpoint current,
            XRegistryCollectionKey resources,
            string authorityKey,
            string resourceId,
            out ArrayOf<XRegistryCollectionAssignments> allocations)
        {
            allocations = default;
            if (string.IsNullOrEmpty(authorityKey))
            {
                return StatusCodes.BadInvalidArgument;
            }
            var updated = new List<XRegistryCollectionAssignments>();
            XRegistryCollectionAssignments? table = null;
            foreach (XRegistryCollectionAssignments collection in current.AllocationCollections)
            {
                if (collection.Collection == resources)
                {
                    table = collection;
                }
                else
                {
                    updated.Add(collection);
                }
            }
            if (table is null)
            {
                // A collection without retained evidence is unverified, not empty.
                return StatusCodes.BadInvalidState;
            }
            string? assigned = table.FindIdentifier(authorityKey);
            if (assigned is not null)
            {
                if (!string.Equals(assigned, resourceId, StringComparison.Ordinal))
                {
                    return StatusCodes.BadInvalidArgument;
                }
                updated.Add(table);
            }
            else
            {
                foreach (XRegistrySourceAssignment row in table.Assignments)
                {
                    if (string.Equals(row.Identifier, resourceId, StringComparison.OrdinalIgnoreCase))
                    {
                        return StatusCodes.BadBrowseNameDuplicated;
                    }
                }
                updated.Add(table.Add(authorityKey, resourceId));
            }
            allocations = [.. updated];
            return StatusCodes.Good;
        }

        private ResourceCollectionState? FindResourceCollection(GroupState group, XRegistryCollectionKey resources)
        {
            var children = new List<BaseInstanceState>();
            group.GetChildren(SystemContext, children);
            return children.Find(child => child is ResourceCollectionState folder &&
                folder.CollectionName?.Value == resources.Name) as ResourceCollectionState;
        }

        private bool HasChildNamed(NodeState collection, string identifier)
        {
            var children = new List<BaseInstanceState>();
            collection.GetChildren(SystemContext, children);
            return children.Exists(child => string.Equals(child.BrowseName.Name, identifier, StringComparison.Ordinal));
        }

        private static bool SameBinding(XRegistryProxyAdmissionRequest admitted, XRegistryProxyAdmissionRequest next)
        {
            XRegistryFederationTarget a = admitted.Target;
            XRegistryFederationTarget b = next.Target;
            return string.Equals(a.ServerUri, b.ServerUri, StringComparison.Ordinal) &&
                string.Equals(a.ResourceXid, b.ResourceXid, StringComparison.Ordinal) &&
                a.ResourceNodeId == b.ResourceNodeId &&
                string.Equals(admitted.GroupId, next.GroupId, StringComparison.Ordinal) &&
                string.Equals(admitted.ResourceId, next.ResourceId, StringComparison.Ordinal) &&
                string.Equals(admitted.Format, next.Format, StringComparison.Ordinal);
        }

        /// <summary>
        /// A placed Proxy and the binding last recorded for it.
        /// </summary>
        private sealed class FederationProxy(ResourceState node, XRegistryProxyAdmissionRequest request)
        {
            public ResourceState Node { get; } = node;

            public XRegistryProxyAdmissionRequest Request { get; set; } = request;
        }

        private readonly Dictionary<XRegistryEntityKey, FederationProxy> m_federationProxies = [];
        private readonly IXRegistryStateStore? m_stateStore;
        private readonly IXRegistryFederationAdmissionPolicy? m_admissionPolicy;
    }
}
