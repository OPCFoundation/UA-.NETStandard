// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.XRegistry;

namespace Opc.Ua.WotCon.Server
{
    /// <summary>
    /// Splits the single combined WoT Connectivity 1.1 model
    /// (<c>http://opcfoundation.org/UA/WoT-Con/</c>) into the two disjoint
    /// static-node slices its NodeManagers own, so the published asset surface
    /// and the additive registry surface are never claimed twice when both the
    /// <see cref="WotConnectivityNodeManager"/> and the
    /// <c>WotRegistryNodeManager</c> operate on the same server.
    /// </summary>
    /// <remarks>
    /// The pinned model places the Registry declarations between the published
    /// asset declarations and their corrected successors. The asset manager
    /// owns both asset bands; the Registry manager owns only the intervening
    /// Registry declarations and the xRegistry base nodes it loads.
    /// </remarks>
    internal static class WotConModelPartition
    {
        /// <summary>
        /// First NodeId of the staged Registry declaration band.
        /// </summary>
        public const uint FirstRegistryNodeId = ObjectTypes.WoTRegistryType;

        /// <summary>
        /// Ensures the xRegistry namespace is present so the combined model's
        /// registry nodes (which reference xRegistry base types while being
        /// created) can be instantiated before the registry slice is removed.
        /// The legacy manager does not own the xRegistry namespace; it merely
        /// needs the URI registered so <see cref="NodeId.Create(uint, string,
        /// NamespaceTable)"/> resolves during predefined-node creation.
        /// </summary>
        public static void EnsureXRegistryNamespace(ISystemContext context)
        {
            context.NamespaceUris.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri);
        }

        /// <summary>
        /// Resolves an already registered namespace without wrapping missing or out-of-range indexes.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="namespaceUris"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">
        /// The namespace is missing or its index cannot be represented by a NodeId.
        /// </exception>
        public static ushort GetRequiredNamespaceIndex(NamespaceTable namespaceUris, string namespaceUri)
        {
            if (namespaceUris == null)
            {
                throw new ArgumentNullException(nameof(namespaceUris));
            }
            int index = namespaceUris.GetIndex(namespaceUri);
            if (index is < 0 or > ushort.MaxValue)
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    $"Namespace '{namespaceUri}' must be registered at a valid OPC UA namespace index.");
            }
            return (ushort)index;
        }

        /// <summary>
        /// Removes Registry declarations, retaining the published asset declarations and their successors.
        /// </summary>
        public static NodeStateCollection RetainLegacyNodes(
            NodeStateCollection nodes, ISystemContext context)
        {
            ushort modelNs = ModelNamespaceIndex(context);
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                if (IsRegistryNode(nodes[i], modelNs))
                {
                    nodes.RemoveAt(i);
                }
            }
            return nodes;
        }

        /// <summary>
        /// Removes the asset declarations, retaining only the
        /// additive registry nodes (and any xRegistry base nodes already in the
        /// collection) for the registry manager to own.
        /// </summary>
        public static NodeStateCollection RetainRegistryNodes(
            NodeStateCollection nodes, ISystemContext context)
        {
            ushort modelNs = ModelNamespaceIndex(context);
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                if (IsLegacyNode(nodes[i], modelNs))
                {
                    nodes.RemoveAt(i);
                }
            }
            return nodes;
        }

        private static ushort ModelNamespaceIndex(ISystemContext context)
        {
            return GetRequiredNamespaceIndex(context.NamespaceUris, Namespaces.WotCon);
        }

        internal static bool IsRegistryNode(NodeId nodeId, ushort modelNs)
        {
            return nodeId.NamespaceIndex == modelNs &&
                nodeId.TryGetValue(out uint id) &&
                id is >= FirstRegistryNodeId and < kFirstAssetSuccessorNodeId;
        }

        internal static bool IsLegacyNode(NodeId nodeId, ushort modelNs)
        {
            return nodeId.NamespaceIndex == modelNs &&
                nodeId.TryGetValue(out uint id) &&
                id is (> 0 and < FirstRegistryNodeId) or
                    (>= kFirstAssetSuccessorNodeId and <= kLastAssetSuccessorNodeId);
        }

        private static bool IsRegistryNode(NodeState node, ushort modelNs)
        {
            return IsRegistryNode(node.NodeId, modelNs);
        }

        private static bool IsLegacyNode(NodeState node, ushort modelNs)
        {
            return IsLegacyNode(node.NodeId, modelNs);
        }

        private const uint kFirstAssetSuccessorNodeId = ObjectTypes.IWoTAsset2Type;

        private const uint kLastAssetSuccessorNodeId =
            Variables.WoTAssetConfiguration2Type_WoTConfigurationParameterName_Placeholder;
    }
}
