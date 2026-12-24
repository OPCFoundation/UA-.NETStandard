// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Opc.Ua.Server;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Mounts a domain Registry already materialized as a component of a facility. The same
    /// Registration manager loads the facility source and owns its Registry subtree.
    /// </summary>
    /// <param name="FacilityNodes">
    /// The domain declarations and instance tree, with the host's Registry metadata and files bound.
    /// </param>
    /// <param name="RegistryNodeId">The assigned instance NodeId of the facility's Registry component.</param>
    /// <param name="RegistryType">The exact generated concrete Registry ObjectType.</param>
    /// <param name="GroupCollections">
    /// All effective-model Group collection keys. Their generated BrowseNames use the configured
    /// Registry namespace; the mounted owner does not create missing folders.
    /// </param>
    public sealed record XRegistryRegistrationMount(
        NodeSource FacilityNodes,
        ExpandedNodeId RegistryNodeId,
        ExpandedNodeId RegistryType,
        ArrayOf<string> GroupCollections)
    {
        /// <summary>
        /// Supplies authorization, manifest semantics and generated payload nodes. Without it, local
        /// payload admission and recovery are disabled.
        /// </summary>
        public IXRegistryLocalPayloadDomain? LocalPayloadDomain { get; init; }

        /// <summary>
        /// Supplies authorization, manifest semantics and generated placement for initial Group admission.
        /// Without it, a mount cannot admit or recover Groups.
        /// </summary>
        public IXRegistryLocalGroupDomain? LocalGroupDomain { get; init; }
    }
}
