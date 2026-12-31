// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Bindings.Observability;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Server.Observability
{
    /// <summary>
    /// A live publication pinned to a committed registry version and resolved view revision.
    /// </summary>
    public sealed class WotOtlpPublication
    {
        /// <summary>
        /// Captures the active document, not the desired version or latest upload.
        /// </summary>
        public WotOtlpPublication(string registryId, WotResource resource, string viewRevision)
        {
            if (resource is null)
            {
                throw new ArgumentNullException(nameof(resource));
            }
            if (string.IsNullOrWhiteSpace(registryId))
            {
                throw new ArgumentException("An origin registry is required.", nameof(registryId));
            }
            if (string.IsNullOrWhiteSpace(viewRevision))
            {
                throw new ArgumentException("An exact resolved view revision is required.", nameof(viewRevision));
            }
            if (resource.Kind != WoTDocumentKindEnum.ThingDescription ||
                !resource.Enabled ||
                resource.ActiveVersion is not { HasContent: true } version ||
                version.VersionId != resource.ActiveVersionId ||
                version.Digest.Length != 32)
            {
                throw new ArgumentException("Expected a committed active TD.", nameof(resource));
            }
            RegistryId = registryId;
            ResourceXid = resource.Xid;
            VersionId = version.VersionId;
            Digest = version.DigestHex;
            Generation = resource.RefreshGeneration;
            ViewRevision = viewRevision;
            m_group = resource.GroupId;
            m_resource = resource.ResourceId;
            m_incarnation = version.IncarnationId;
        }

        /// <summary>
        /// Gets the operator-assigned origin registry identity.
        /// </summary>
        public string RegistryId { get; }

        /// <summary>
        /// Gets the logical TD owner in that registry.
        /// </summary>
        public string ResourceXid { get; }

        /// <summary>
        /// Gets the committed version identifier.
        /// </summary>
        public string VersionId { get; }

        /// <summary>
        /// Gets the committed version's content digest.
        /// </summary>
        public string Digest { get; }

        /// <summary>
        /// Gets the active projection generation.
        /// </summary>
        public uint Generation { get; }

        /// <summary>
        /// Gets the approved resolved view revision.
        /// </summary>
        public string ViewRevision { get; }

        /// <summary>
        /// Checks that the originating publication is still active.
        /// </summary>
        internal bool IsCurrent(WotRegistrySnapshot snapshot)
        {
            WotResource? resource = snapshot.FindResource(m_group, m_resource);
            return resource is { Enabled: true } &&
                resource.ActiveVersionId == VersionId &&
                resource.RefreshGeneration == Generation &&
                resource.ActiveVersion is { HasContent: true } version &&
                version.IncarnationId == m_incarnation &&
                version.DigestHex == Digest;
        }

        private readonly string m_group;
        private readonly string m_resource;
        private readonly Guid m_incarnation;
    }

    /// <summary>
    /// Local, thread-safe policy for a live export. Checks must be nonblocking. No grant is implicit.
    /// </summary>
    public interface IWotOtlpPolicy
    {
        /// <summary>
        /// Approves the complete publication, required fields, scheme and effective targets.
        /// Returns a stable, export-only provider scoped to this approval and credential revision.
        /// Return null on revocation, or a new provider for a new revision requiring reactivation.
        /// </summary>
        IWotCredentialProvider? Authorize(WotOtlpPublication publication, WotOtlpBinding binding);

        /// <summary>
        /// Checks the exact output, resource and every disclosed field and attribute for this route.
        /// </summary>
        bool CanSend(WotOtlpPublication publication, WotOtlpBinding binding, WotOtlpRecord record);

        /// <summary>
        /// Checks the current operator's right to inspect this route.
        /// </summary>
        bool CanInspect(WotOtlpPublication publication, WotOtlpBinding binding);

        /// <summary>
        /// Returns safe operator text from an untrusted receiver message, or null to withhold it.
        /// </summary>
        string? RedactReceiverMessage(string message);
    }
}
