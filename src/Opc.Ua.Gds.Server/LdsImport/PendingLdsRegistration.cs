// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// A Server found on a LocalDiscoveryServer that waits for approval.
    /// </summary>
    public sealed class PendingLdsRegistration
    {
        internal PendingLdsRegistration(
            LdsRegistration registration,
            ArrayOf<string> discoveryServerUrls,
            NodeId applicationId,
            bool hasConflict)
        {
            Registration = registration;
            DiscoveryServerUrls = discoveryServerUrls;
            ApplicationId = applicationId;
            HasConflict = hasConflict;
        }

        /// <summary>
        /// The ApplicationUri of the Server.
        /// </summary>
        public string ApplicationUri => Registration.ApplicationUri;

        /// <summary>
        /// A copy of the record the approval adds to the GDS.
        /// </summary>
        public ApplicationRecordDataType Application => Registration.ToRecord(ApplicationId);

        /// <summary>
        /// The LocalDiscoveryServers that report the Server with this content.
        /// </summary>
        public ArrayOf<string> DiscoveryServerUrls { get; }

        /// <summary>
        /// The imported record this changes, or a null NodeId for a new Server.
        /// </summary>
        public NodeId ApplicationId { get; }

        /// <summary>
        /// Whether several LocalDiscoveryServers report the ApplicationUri. If
        /// they disagree, each variant is a pending entry of its own and only
        /// one of them can be registered.
        /// </summary>
        public bool HasConflict { get; }

        /// <summary>
        /// The immutable content that is approved.
        /// </summary>
        internal LdsRegistration Registration { get; }
    }
}
