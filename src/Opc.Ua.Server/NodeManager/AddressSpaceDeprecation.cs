// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Messages and the diagnostic id of the <c>[Obsolete]</c> attributes on the
    /// address space helpers of <see cref="AsyncCustomNodeManager"/> that 2.1 replaced
    /// with <see cref="IAddressSpaceEditor"/> (<see cref="AsyncCustomNodeManager.AddressSpace"/>).
    /// </summary>
    /// <remarks>
    /// On .NET 5 and later the deprecation is reported as <c>UA0032</c>, which the
    /// migration analyzer package fixes automatically. On .NET Framework the attribute
    /// carries no diagnostic id and the compiler reports <c>CS0618</c>. Each obsolete
    /// member forwards to the editor and keeps the model change behaviour of the member
    /// it replaces.
    /// </remarks>
    internal static class AddressSpaceDeprecation
    {
        /// <summary>
        /// The diagnostic id reported for every obsolete address space helper.
        /// </summary>
        public const string DiagnosticId = "UA0032";

        /// <summary>
        /// The help link for <see cref="DiagnosticId"/>.
        /// </summary>
        public const string UrlFormat =
            "https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/migrate/2.1/node-managers.md#ua0032";

        private const string kSee = " See docs/migrate/2.1/node-managers.md.";

        /// <summary>
        /// Message for <c>AddPredefinedNodeAsync(NodeState, CancellationToken)</c>.
        /// </summary>
        public const string AddPredefinedNodeAsync =
            "Use AddressSpace.AddNodeAsync(node, new AddNodeOptions { EmitModelChange = false }, cancellationToken)." +
            kSee;

        /// <summary>
        /// Message for <c>AddNode(NodeState)</c> and <c>AddPredefinedNodeSynchronously(NodeState)</c>.
        /// </summary>
        public const string AddNode =
            "Use AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false })." + kSee;

        /// <summary>
        /// Message for <c>AddNodeAsync(ServerSystemContext, NodeId, BaseInstanceState, CancellationToken)</c>.
        /// </summary>
        public const string AddNodeAsync =
            "Use AddressSpace.AddNodeAsync(instance, new AddNodeOptions { ParentId = parentId, " +
            "NodeIds = NodeIdAssignment.Assign }, cancellationToken)." +
            kSee;

        /// <summary>
        /// Message for <c>CreateNodeAsync</c>.
        /// </summary>
        public const string CreateNodeAsync =
            "Use AddressSpace.CreateInstanceAsync(parentId, referenceTypeId, browseName, instance, cancellationToken)." +
            kSee;

        /// <summary>
        /// Message for <c>DeleteNodeAsync(ServerSystemContext, NodeId, ...)</c>.
        /// </summary>
        public const string DeleteNodeAsync =
            "Use AddressSpace.RemoveNodeAsync(nodeId, cancellationToken); pass " +
            "new RemoveNodeOptions { EmitModelChange = false } to suppress the model change event." +
            kSee;

        /// <summary>
        /// Message for <c>ReplacePredefinedInstanceSubtypeAsync</c> and <see cref="IPredefinedNodeSubtypeReplacer"/>.
        /// </summary>
        public const string ReplacePredefinedInstanceSubtypeAsync =
            "Use AddressSpace.ReplaceInstanceAsync(existing, replacement, new ReplaceInstanceOptions { ... }, " +
            "cancellationToken); resolve managers through IAddressSpaceEditorProvider." +
            kSee;

        /// <summary>
        /// Message for <c>AddReferenceFromNodeAsync</c> and <c>AddExternalReferenceAsync</c>.
        /// </summary>
        public const string AddReferenceAsync =
            "Use AddressSpace.AddReferenceAsync(sourceId, referenceTypeId, isInverse, target.NodeId, " +
            "cancellationToken), which also emits a model change event after activation." +
            kSee;

        /// <summary>
        /// Message for <c>SetNamespaces</c>, <c>SetNamespaceIndexes</c> and the <c>NamespaceUris</c> setter.
        /// </summary>
        public const string SetNamespaces =
            "Pass the namespace URIs to the AsyncCustomNodeManager constructor." + kSee;
    }
}
