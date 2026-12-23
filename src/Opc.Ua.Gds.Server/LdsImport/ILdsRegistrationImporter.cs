// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// Imports the Servers registered with LocalDiscoveryServers into the GDS
    /// and lets an administrator approve them.
    /// </summary>
    /// <remarks>
    /// OPC 10000-12 defines no Method for the approval. The members of this
    /// interface do not check who calls them; an application that offers them
    /// to users must restrict them to the DiscoveryAdmin Role
    /// (OPC 10000-12 §6.2). A remote DiscoveryAdmin can approve a Server by
    /// calling RegisterApplication with its record.
    /// </remarks>
    public interface ILdsRegistrationImporter
    {
        /// <summary>
        /// The Servers that wait for an administrator's decision. FindApplications
        /// and QueryApplications do not return them.
        /// </summary>
        ArrayOf<PendingLdsRegistration> PendingRegistrations { get; }

        /// <summary>
        /// Registers a pending Server with the GDS, or updates the record that
        /// was imported before.
        /// </summary>
        /// <param name="registration">The entry of <see cref="PendingRegistrations"/>
        /// the administrator reviewed.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The ApplicationId of the record.</returns>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadNotFound"/> if the entry is no longer pending
        /// with the reviewed content, LocalDiscoveryServers and conflict state;
        /// <see cref="StatusCodes.BadInvalidState"/> after the GDS stopped.</exception>
        ValueTask<NodeId> ApproveAsync(
            PendingLdsRegistration registration,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Rejects a pending Server. It is not offered again until its
        /// registration changes or was removed from the LocalDiscoveryServer.
        /// </summary>
        /// <param name="registration">The entry of <see cref="PendingRegistrations"/>
        /// the administrator reviewed.</param>
        /// <returns><c>false</c> if the entry is no longer pending with the
        /// reviewed content, LocalDiscoveryServers and conflict state.</returns>
        bool Reject(PendingLdsRegistration registration);

        /// <summary>
        /// Reads all LocalDiscoveryServers now instead of at the next interval.
        /// Canceled when the GDS stops.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask RefreshAsync(CancellationToken cancellationToken = default);
    }
}
