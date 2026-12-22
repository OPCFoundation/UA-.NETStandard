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
            ApplicationRecordDataType? existing,
            bool hasConflict)
        {
            Registration = registration;
            DiscoveryServerUrls = discoveryServerUrls;
            ApplicationId = existing?.ApplicationId ?? NodeId.Null;
            HasConflict = hasConflict;
            m_record = registration.ToRecord(ApplicationId, existing);
            RecordFingerprint = LdsRegistration.ComputeFingerprint(m_record);
        }

        /// <summary>
        /// The ApplicationUri of the Server.
        /// </summary>
        public string ApplicationUri => Registration.ApplicationUri;

        /// <summary>
        /// A copy of the record as the approval writes it to the GDS.
        /// </summary>
        public ApplicationRecordDataType Application => CoreUtils.Clone(m_record)!;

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
        /// The registration on the LocalDiscoveryServer.
        /// </summary>
        internal LdsRegistration Registration { get; }

        /// <summary>
        /// Identifies the content of <see cref="Application"/>.
        /// </summary>
        internal string RecordFingerprint { get; }

        private readonly ApplicationRecordDataType m_record;
    }
}
