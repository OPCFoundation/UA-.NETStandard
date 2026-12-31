// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    public partial class XRegistryRegistrationNodeManager
    {
        /// <summary>
        /// Durably admits a standalone Group. The policy authorizes the exact revision; the owner reserves the
        /// GroupId in the retained Group collection assignment, records empty retained evidence for the Group's
        /// Resource collection, publishes the typed Group record and places the Group only on a durable decision.
        /// </summary>
        /// <param name="groupId">The local GroupId.</param>
        /// <param name="cancellationToken">
        /// Cancels the attempt; after publication starts the outcome is indeterminate.
        /// </param>
        public async ValueTask<XRegistryGroupAdmissionResult> AdmitRegistryGroupAsync(
            string groupId,
            CancellationToken cancellationToken = default)
        {
            IXRegistryStateStore? store = m_stateStore;
            IXRegistryGroupAdmissionPolicy? policy = m_groupPolicy;
            if (store is null || policy is null)
            {
                return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadNotSupported);
            }
            if (string.IsNullOrEmpty(groupId) || !IsEntityIdentifier(groupId))
            {
                return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidArgument);
            }

            XRegistryGroupAdmissionResult result;
            List<XRegistryEventChange>? changes = null;
            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!m_addressSpaceReady ||
                    m_registry is null ||
                    m_groupCollection is null ||
                    m_groupsKey is not { } groupsKey)
                {
                    return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                if (m_groups.ContainsKey(groupId))
                {
                    return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadNodeIdExists);
                }
                var key = XRegistryEntityKey.CreateGroup(groupsKey, groupId);
                var resources = XRegistryCollectionKey.ForResources(key, m_resourcesAttributeName);
                var admission = new XRegistryGroupAdmission(key, restoration: false);

                XRegistryStateDecision decision;
                IXRegistryStateRevisionLease lease = await store.CaptureAsync(
                    m_registryKey, cancellationToken).ConfigureAwait(false);
                try
                {
                    XRegistryStateCheckpoint current = lease.Checkpoint;
                    if (!TryReadGroups(policy, current, out ArrayOf<XRegistryGroupBinding> durable))
                    {
                        return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidState);
                    }
                    if (FindGroup(durable, key) is not null)
                    {
                        // An admitted Group is re-exposed by restoration, never admitted twice.
                        return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidState);
                    }
                    string authorityKey = policy.GetSourceAuthorityKey(admission);
                    if (string.IsNullOrEmpty(authorityKey))
                    {
                        return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidArgument);
                    }
                    string? viewKey = await policy.AuthorizeAsync(current.Revision, admission, cancellationToken)
                        .ConfigureAwait(false);
                    if (viewKey is null)
                    {
                        return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadUserAccessDenied);
                    }
                    StatusCode refusal = AssignIdentifier(
                        current, groupsKey, authorityKey, groupId,
                        out ArrayOf<XRegistryCollectionAssignments> allocations);
                    if (StatusCode.IsBad(refusal))
                    {
                        return XRegistryGroupAdmissionResult.Denied(refusal);
                    }
                    if (!HasCollection(allocations, resources))
                    {
                        allocations = [.. allocations, new XRegistryCollectionAssignments(resources, [])];
                    }
                    var binding = new XRegistryGroupBinding(key, authorityKey);
                    var candidate = new XRegistryStateCheckpoint(
                        new XRegistryStateRevision(m_registryKey, current.Revision.Number + 1, Guid.NewGuid()),
                        policy.ComposeManifest(current, binding),
                        current.Payloads,
                        allocations);
                    if (!PersistsGroup(policy, candidate, durable, binding) ||
                        !ProxyBindingsUnchanged(current, candidate))
                    {
                        return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidState);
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
                finally
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }

                switch (decision.Disposition)
                {
                    case XRegistryStateDisposition.NotPublished:
                        return new XRegistryGroupAdmissionResult(
                            XRegistryProxyAdmissionStatus.Denied, StatusCodes.BadInvalidState, decision, key);
                    case XRegistryStateDisposition.Durable:
                        break;
                    default:
                        return new XRegistryGroupAdmissionResult(
                            XRegistryProxyAdmissionStatus.Indeterminate, StatusCodes.BadInvalidState, decision, key);
                }
                result = await PlaceDurableGroupLockedAsync(key, decision).ConfigureAwait(false);
                if (result.Status == XRegistryProxyAdmissionStatus.Admitted)
                {
                    changes = BuildGroupCreatedChangesLocked(m_groups[groupId]);
                }
            }
            await ReportChangesAsync(changes, m_registry).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// Reads the typed standalone Group records of the selected durable checkpoint. Each record is checked
        /// against this Registry's Group collection, its retained identifier assignment and the retained evidence
        /// of its Resource collection. The records are evidence for restoration only; none is placed until
        /// <see cref="RestoreRegistryGroupAsync"/> re-authorizes it.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// No state store or Group admission policy is configured (<c>BadNotSupported</c>), or the selected
        /// records cannot be read or contradict the retained assignments (<c>BadInvalidState</c>).
        /// </exception>
        public async ValueTask<ArrayOf<XRegistryGroupBinding>> ReadRegistryGroupBindingsAsync(
            CancellationToken cancellationToken = default)
        {
            IXRegistryStateStore store = m_stateStore ??
                throw new ServiceResultException(StatusCodes.BadNotSupported, "No Registry state store.");
            IXRegistryGroupAdmissionPolicy policy = m_groupPolicy ??
                throw new ServiceResultException(StatusCodes.BadNotSupported, "No Group admission policy.");
            IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                return ReadVerifiedGroups(policy, lease.Checkpoint);
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Re-exposes an admitted standalone Group after restart. The exact record must be selected durable state
        /// with its retained assignment, and the policy must authorize the current revision. Nothing is published
        /// and nothing is placed on refusal. Proxy bindings beneath the Group are not restored by this call.
        /// </summary>
        /// <param name="binding">A record returned by <see cref="ReadRegistryGroupBindingsAsync"/>.</param>
        /// <param name="cancellationToken">Cancels the attempt.</param>
        /// <exception cref="ArgumentNullException">The record is null.</exception>
        public async ValueTask<XRegistryGroupAdmissionResult> RestoreRegistryGroupAsync(
            XRegistryGroupBinding binding,
            CancellationToken cancellationToken = default)
        {
            if (binding is null)
            {
                throw new ArgumentNullException(nameof(binding));
            }
            IXRegistryStateStore? store = m_stateStore;
            IXRegistryGroupAdmissionPolicy? policy = m_groupPolicy;
            if (store is null || policy is null)
            {
                return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadNotSupported);
            }
            XRegistryEntityKey key = binding.Group;
            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!m_addressSpaceReady || m_registry is null || m_groupCollection is null)
                {
                    return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                if (key.OwningCollection != m_groupsKey)
                {
                    return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidState);
                }
                if (m_groups.ContainsKey(key.Identifier))
                {
                    return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadNodeIdExists);
                }
                IXRegistryStateRevisionLease lease = await store.CaptureAsync(m_registryKey, cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    XRegistryStateCheckpoint current = lease.Checkpoint;
                    if (!TrySelectGroup(policy, current, binding))
                    {
                        return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadInvalidState);
                    }
                    if (await policy.AuthorizeAsync(
                        current.Revision, new XRegistryGroupAdmission(key, restoration: true), cancellationToken)
                        .ConfigureAwait(false) is null)
                    {
                        return XRegistryGroupAdmissionResult.Denied(StatusCodes.BadUserAccessDenied);
                    }
                    return await PlaceDurableGroupLockedAsync(key, XRegistryStateDecision.Durable(current))
                        .ConfigureAwait(false);
                }
                finally
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private async ValueTask<XRegistryGroupAdmissionResult> PlaceDurableGroupLockedAsync(
            XRegistryEntityKey key,
            XRegistryStateDecision decision)
        {
            try
            {
                GroupState group = await CreateGroupNodeAsync(key.Identifier, CancellationToken.None)
                    .ConfigureAwait(false);
                m_durableGroups.Add(key.Identifier);
                return new XRegistryGroupAdmissionResult(
                    XRegistryProxyAdmissionStatus.Admitted, StatusCodes.Good, decision, key, group.NodeId);
            }
            catch (Exception e) when (e is ServiceResultException or ArgumentException or InvalidOperationException)
            {
                return new XRegistryGroupAdmissionResult(
                    XRegistryProxyAdmissionStatus.DurableNotProjected, StatusCodes.BadInternalError, decision, key);
            }
        }

        private bool TrySelectGroup(
            IXRegistryGroupAdmissionPolicy policy,
            XRegistryStateCheckpoint checkpoint,
            XRegistryGroupBinding binding)
        {
            try
            {
                return FindGroup(ReadVerifiedGroups(policy, checkpoint), binding.Group) is { } recorded &&
                    recorded.Matches(binding);
            }
            catch (ServiceResultException)
            {
                return false;
            }
        }

        private ArrayOf<XRegistryGroupBinding> ReadVerifiedGroups(
            IXRegistryGroupAdmissionPolicy policy,
            XRegistryStateCheckpoint checkpoint)
        {
            if (!TryReadGroups(policy, checkpoint, out ArrayOf<XRegistryGroupBinding> groups))
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "The selected Group records cannot be read.");
            }
            foreach (XRegistryGroupBinding group in groups)
            {
                XRegistryEntityKey key = group.Group;
                if (key.Registry != m_registryKey ||
                    key.OwningCollection is not { } collection ||
                    collection != m_groupsKey ||
                    !string.Equals(
                        FindAssignment(checkpoint, collection, group.AuthorityKey), key.Identifier,
                        StringComparison.Ordinal) ||
                    !HasCollection(
                        checkpoint.AllocationCollections,
                        XRegistryCollectionKey.ForResources(key, m_resourcesAttributeName)))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState, "A Group record contradicts the retained assignments.");
                }
            }
            return groups;
        }

        private static bool TryReadGroups(
            IXRegistryGroupAdmissionPolicy policy,
            XRegistryStateCheckpoint checkpoint,
            out ArrayOf<XRegistryGroupBinding> groups)
        {
            try
            {
                groups = policy.ReadGroupBindings(checkpoint);
                return !groups.IsNull;
            }
            catch (Exception)
            {
                // Unreadable owner state is never treated as an empty record set.
                groups = default;
                return false;
            }
        }

        private static bool PersistsGroup(
            IXRegistryGroupAdmissionPolicy policy,
            XRegistryStateCheckpoint candidate,
            ArrayOf<XRegistryGroupBinding> durable,
            XRegistryGroupBinding binding)
        {
            if (!TryReadGroups(policy, candidate, out ArrayOf<XRegistryGroupBinding> next) ||
                FindGroup(next, binding.Group) is not { } written ||
                !written.Matches(binding))
            {
                return false;
            }
            foreach (XRegistryGroupBinding previous in durable)
            {
                if (FindGroup(next, previous.Group) is not { } kept || !kept.Matches(previous))
                {
                    return false;
                }
            }
            return next.Count == durable.Count + 1;
        }

        /// <summary>
        /// Returns whether a Proxy candidate keeps every durable Group record exactly. Without a Group policy
        /// there is no Group record owner to check.
        /// </summary>
        private bool GroupRecordsUnchanged(XRegistryStateCheckpoint current, XRegistryStateCheckpoint candidate)
        {
            IXRegistryGroupAdmissionPolicy? policy = m_groupPolicy;
            if (policy is null)
            {
                return true;
            }
            if (!TryReadGroups(policy, current, out ArrayOf<XRegistryGroupBinding> before) ||
                !TryReadGroups(policy, candidate, out ArrayOf<XRegistryGroupBinding> after) ||
                before.Count != after.Count)
            {
                return false;
            }
            foreach (XRegistryGroupBinding previous in before)
            {
                if (FindGroup(after, previous.Group) is not { } kept || !kept.Matches(previous))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Returns whether a Group candidate keeps every durable Proxy binding exactly. Without a federation
        /// policy there is no Proxy binding owner to check.
        /// </summary>
        private bool ProxyBindingsUnchanged(XRegistryStateCheckpoint current, XRegistryStateCheckpoint candidate)
        {
            IXRegistryFederationAdmissionPolicy? policy = m_admissionPolicy;
            if (policy is null)
            {
                return true;
            }
            if (!TryReadBindings(policy, current, out ArrayOf<XRegistryProxyBinding> before) ||
                !TryReadBindings(policy, candidate, out ArrayOf<XRegistryProxyBinding> after) ||
                before.Count != after.Count)
            {
                return false;
            }
            foreach (XRegistryProxyBinding previous in before)
            {
                if (FindBinding(after, previous.Proxy) is not { } kept || !kept.Matches(previous))
                {
                    return false;
                }
            }
            return true;
        }

        private static XRegistryGroupBinding? FindGroup(ArrayOf<XRegistryGroupBinding> groups, XRegistryEntityKey key)
        {
            foreach (XRegistryGroupBinding group in groups)
            {
                if (group is not null && group.Group == key)
                {
                    return group;
                }
            }
            return null;
        }

        private static bool HasCollection(
            ArrayOf<XRegistryCollectionAssignments> allocations,
            XRegistryCollectionKey collection)
        {
            foreach (XRegistryCollectionAssignments assignments in allocations)
            {
                if (assignments.Collection == collection)
                {
                    return true;
                }
            }
            return false;
        }

        private readonly HashSet<string> m_durableGroups = new(StringComparer.Ordinal);
        private readonly IXRegistryGroupAdmissionPolicy? m_groupPolicy;
    }
}
