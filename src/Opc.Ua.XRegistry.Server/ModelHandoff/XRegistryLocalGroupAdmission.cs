// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Requests an initial Group in an exact, already mounted collection. Source identity is the
    /// domain's original container or plugin name, not a local GroupId.
    /// </summary>
    public sealed record XRegistryLocalGroupRequest(XRegistryCollectionKey Collection, string SourceIdentity);

    /// <summary>
    /// Authorizes the exact Group request and revision with a retained source key and a publication view.
    /// </summary>
    public sealed record XRegistryLocalGroupGrant(string SourceAuthorityKey, string ViewKey);

    /// <summary>
    /// Describes the generated Group type and its mandatory Resource collections in the effective Model.
    /// </summary>
    public sealed record XRegistryLocalGroupPlacement(
        ExpandedNodeId GroupType, ArrayOf<(string Name, ExpandedNodeId Type)> ResourceCollections);

    /// <summary>
    /// Trusted domain extension for mounted Group admission. It supplies explicit authorization and
    /// the complete manifest encoding. This interface does not enable any UA Method.
    /// </summary>
    public interface IXRegistryLocalGroupDomain
    {
        /// <summary>
        /// Authorizes the full request against a selected revision, or returns null to deny. Must not
        /// reenter the owner or state store, including when called inside its publication fence.
        /// </summary>
        ValueTask<XRegistryLocalGroupGrant?> AuthorizeAsync(
            XRegistryStateRevision revision,
            XRegistryLocalGroupRequest request,
            CancellationToken cancellationToken);

        /// <summary>
        /// Encodes the complete successor manifest with the new Group's immutable definition and
        /// preserves every unrelated record from the selected manifest.
        /// </summary>
        ByteString ComposeManifest(
            XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group);

        /// <summary>
        /// Verifies that the manifest admits this exact Group definition, not just its reservation.
        /// </summary>
        bool MatchesManifest(
            XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group);

        /// <summary>
        /// Supplies the effective Model placement for the qualified Group collection.
        /// </summary>
        XRegistryLocalGroupPlacement GetPlacement(XRegistryCollectionKey groups);

        /// <summary>
        /// Creates a detached generated Group with its domain identity and mandatory resource folders.
        /// The owner sets its qualified local identity after durable admission.
        /// </summary>
        GroupState CreateGroup(ISystemContext context, GroupCollectionState parent, XRegistryLocalGroupRequest request);
    }

    /// <summary>
    /// An owner-issued committed Group identity and its admitted Resource collections.
    /// </summary>
    public sealed record XRegistryLocalGroupSelection(
        XRegistryEntityKey Group,
        NodeId GroupNodeId,
        ArrayOf<XRegistryCollectionKey> ResourceCollections);

    /// <summary>
    /// The Group admission result. A missing selection makes no claim that a Group was placed.
    /// Resolve an uncertain attempt using its decision stamp before retrying.
    /// </summary>
    public sealed record XRegistryLocalGroupResult(
        StatusCode StatusCode, XRegistryStateDecision? Decision = null, XRegistryLocalGroupSelection? Selection = null);
}
