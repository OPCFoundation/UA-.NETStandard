// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// A server-side request to admit one immutable local payload to an existing Group.
    /// </summary>
    /// <param name="Collection">The exact Resource collection key, including Registry and Group ownership.</param>
    /// <param name="SourceIdentity">The original authored identity, not a local ResourceId.</param>
    /// <param name="ContentType">The exact media type of the immutable content.</param>
    /// <param name="Content">The bytes to stage; a present empty value is allowed.</param>
    public sealed record XRegistryLocalPayloadRequest(
        XRegistryCollectionKey Collection, string SourceIdentity, string ContentType, ByteString Content)
    {
        /// <summary>
        /// Optional domain kind to authorize and retain in the domain's immutable manifest.
        /// </summary>
        public int? DomainKind { get; init; }
    }

    /// <summary>
    /// Authorization for the exact request and revision, supplied by the mounted domain.
    /// </summary>
    /// <param name="SourceAuthorityKey">The exact source key that owns the retained allocation.</param>
    /// <param name="ViewKey">The authorization view key to recheck at commit.</param>
    public sealed record XRegistryLocalPayloadGrant(string SourceAuthorityKey, string ViewKey);

    /// <summary>
    /// Domain extension for authorized local payload admission; no implementation is supplied by the owner.
    /// This does not wire a UA Method. A wire adapter must enforce its own Session and channel checks.
    /// </summary>
    public interface IXRegistryLocalPayloadDomain
    {
        /// <summary>
        /// Authorizes the full request against a selected revision, or returns null to deny. Must not
        /// reenter the owner or state store, including when called inside its publication fence.
        /// </summary>
        ValueTask<XRegistryLocalPayloadGrant?> AuthorizeAsync(
            XRegistryStateRevision revision,
            XRegistryLocalPayloadRequest request,
            CancellationToken cancellationToken);

        /// <summary>
        /// Encodes the complete successor manifest with the immutable domain metadata and payload association.
        /// </summary>
        ByteString ComposeManifest(
            XRegistryStateCheckpoint current, XRegistryLocalPayloadRequest request, XRegistryPayloadReference payload);

        /// <summary>
        /// Verifies that the selected manifest already admits this exact immutable definition.
        /// </summary>
        bool MatchesManifest(
            XRegistryStateCheckpoint current, XRegistryLocalPayloadRequest request, XRegistryPayloadReference payload);

        /// <summary>
        /// Returns the effective Model's concrete, native placement for the selected collection.
        /// </summary>
        XRegistryResourcePlacement GetPlacement(XRegistryCollectionKey collection);

        /// <summary>
        /// Creates a detached logical Resource or exact Version, depending on its parent. Bind read-only
        /// file behavior to the supplied committed bytes; the domain owns the lifetime of those bindings.
        /// The Registry owner sets entity keys, NodeIds and the logical default.
        /// </summary>
        ResourceState CreateResource(
            ISystemContext context,
            NodeState parent,
            XRegistryLocalPayloadRequest request,
            XRegistryPayloadReference payload,
            ByteString committedBytes);

        /// <summary>
        /// Creates the concrete Versions folder and sets it on the detached logical Resource.
        /// </summary>
        ResourceVersionsState CreateVersions(ISystemContext context, ResourceState logical);
    }

    /// <summary>
    /// The separate committed logical Resource and exact Version and their registered NodeIds.
    /// </summary>
    public sealed record XRegistryLocalPayloadSelection(
        XRegistryEntityKey LogicalResource,
        NodeId ResourceNodeId,
        XRegistryPayloadReference Payload,
        NodeId VersionNodeId)
    {
        /// <summary>
        /// Gets the exact Version owning the committed payload bytes.
        /// </summary>
        public XRegistryEntityKey ExactVersion => Payload.Version;
    }

    /// <summary>
    /// Admission or authorized recovery result. Without a selection, no successful placement is asserted.
    /// A lost decision is not a refusal; use the attempted revision to resolve it before retrying.
    /// </summary>
    public sealed record XRegistryLocalPayloadResult(
        StatusCode StatusCode,
        XRegistryStateDecision? Decision = null,
        XRegistryLocalPayloadSelection? Selection = null);
}
