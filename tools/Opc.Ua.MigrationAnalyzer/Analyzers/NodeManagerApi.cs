// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Opc.Ua.MigrationAnalyzer.Analyzers
{
    /// <summary>
    /// The node manager API that 2.1 replaced with <c>DefineAddressSpace</c> and the
    /// address space editor, and the replacement each diagnostic names.
    /// </summary>
    internal static class NodeManagerApi
    {
        /// <summary>The base class of the in-memory node managers.</summary>
        public const string AsyncCustomNodeManager = "Opc.Ua.Server.AsyncCustomNodeManager";

        /// <summary>The node manager interface.</summary>
        public const string IAsyncNodeManager = "Opc.Ua.Server.IAsyncNodeManager";

        /// <summary>
        /// The 2.0 virtuals that 2.1 removed or made non-virtual, with their replacement (UA0033).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> RemovedOverrides =
            new Dictionary<string, string>(System.StringComparer.Ordinal)
            {
                ["LoadPredefinedNodesAsync"] =
                    "Override DefineAddressSpace and call definition.AddNodes(context => nodes) or " +
                    "definition.AddNodeSetResource(assembly, resourcePath).",
                ["CreateAddressSpaceAsync"] =
                    "Override DefineAddressSpace: definition.Configure(...) runs during activation, " +
                    "definition.OnActivated(...) after it, definition.ConfigureFluent(...) configures the fluent builder.",
                ["AddBehaviourToPredefinedNodeAsync"] =
                    "Override DefineAddressSpace and register definition.OnInstanceOf<T>(typeId, hook, create) per type " +
                    "and definition.OnNode<T>, BindMethod or BindValue per node.",
                ["AddPredefinedNodeAsync"] =
                    "Override OnPredefinedNodeAdded(context, node) to observe registered nodes.",
                ["RemovePredefinedNodeAsync"] =
                    "Override OnPredefinedNodeRemoved(context, node) to observe removed nodes.",
                ["AddReverseReferencesAsync"] =
                    "Remove the override: activation publishes the references to other node managers.",
            };

        /// <summary>
        /// The 2.0 helpers that 2.1 removed without an obsolete forwarder, with their replacement (UA0034).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> RemovedHelpers =
            new Dictionary<string, string>(System.StringComparer.Ordinal)
            {
                ["LoadPredefinedNodesAsync"] =
                    "Describe the nodes in DefineAddressSpace with definition.AddNodes(...) or " +
                    "definition.AddNodeSetResource(assembly, resourcePath).",
                ["AddPredefinedNodeAsync"] =
                    "Use AddressSpace.AddNodeAsync(node, options, cancellationToken), or activation.Editor.AddNodeAsync " +
                    "in a definition.Configure step; the editor publishes references to parents of other managers.",
                ["AddBehaviourToPredefinedNodeAsync"] =
                    "Register definition.OnInstanceOf<T> or definition.OnNode<T> hooks in DefineAddressSpace.",
                ["AddReverseReferencesAsync"] =
                    "Remove the call: activation publishes the references to other node managers.",
                ["AddExternalReference"] =
                    "Use AddressSpace.AddReferenceAsync(sourceId, referenceTypeId, isInverse, targetId, cancellationToken).",
                ["RemovePredefinedNodeAsync"] =
                    "Use AddressSpace.RemoveNodeAsync(node, options, cancellationToken).",
                ["CompleteConfigureAsync"] =
                    "Remove the call: activation completes the fluent configuration; configure it with " +
                    "definition.ConfigureFluent(...) in DefineAddressSpace.",
                ["RegisterAuthoredNodesAsync"] =
                    "Remove the call: activation registers the authored nodes.",
                ["ResumeAuthoredNodesRegistrationAsync"] =
                    "Remove the call: activation registers the authored nodes.",
                ["SealConfigurationAsync"] =
                    "Remove the call: activation seals the fluent configuration.",
                ["NotifyPredefinedNodeAdded"] =
                    "Remove the call: nodes added through AddressSpace reach the fluent dispatcher.",
            };

        /// <summary>The replacement of the removed <c>IAsyncNodeManager.AddNode</c> (UA0034).</summary>
        public const string InterfaceAddNode =
            "Use (manager as IAddressSpaceEditorProvider)?.AddressSpace.AddNode(node, options).";

        /// <summary>
        /// The obsolete forwarders of <c>AsyncCustomNodeManager</c>, with their replacement (UA0032).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> ObsoleteHelpers =
            new Dictionary<string, string>(System.StringComparer.Ordinal)
            {
                ["AddPredefinedNodeAsync"] =
                    "AddressSpace.AddNodeAsync(node, new AddNodeOptions { EmitModelChange = false }, cancellationToken)",
                ["AddNode"] = "AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false })",
                ["AddPredefinedNodeSynchronously"] =
                    "AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false })",
                ["AddNodeAsync"] =
                    "AddressSpace.AddNodeAsync(instance, new AddNodeOptions { ParentId = parentId, " +
                    "NodeIds = NodeIdAssignment.Assign }, cancellationToken)",
                ["CreateNodeAsync"] =
                    "AddressSpace.CreateInstanceAsync(parentId, referenceTypeId, browseName, instance, cancellationToken)",
                ["DeleteNodeAsync"] = "AddressSpace.RemoveNodeAsync(nodeId, cancellationToken)",
                ["ReplacePredefinedInstanceSubtypeAsync"] =
                    "AddressSpace.ReplaceInstanceAsync(existing, replacement, options, cancellationToken)",
                ["AddReferenceFromNodeAsync"] =
                    "AddressSpace.AddReferenceAsync(sourceId, referenceTypeId, isInverse, target.NodeId, cancellationToken)",
                ["AddExternalReferenceAsync"] =
                    "AddressSpace.AddReferenceAsync(sourceId, referenceTypeId, isInverse, target.NodeId, cancellationToken)",
                ["SetNamespaces"] = "the namespace URIs of the AsyncCustomNodeManager constructor",
                ["SetNamespaceIndexes"] = "the namespace URIs of the AsyncCustomNodeManager constructor",
            };

        /// <summary>
        /// True when <paramref name="type"/> is <c>AsyncCustomNodeManager</c> or derives from it.
        /// </summary>
        public static bool IsCustomNodeManager(ITypeSymbol type)
        {
            for (ITypeSymbol current = type; current != null; current = current.BaseType)
            {
                if (current.ToDisplayString() == AsyncCustomNodeManager)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True when <paramref name="type"/> is or implements <c>IAsyncNodeManager</c>.
        /// </summary>
        public static bool IsNodeManager(ITypeSymbol type)
        {
            if (type is null)
            {
                return false;
            }
            if (type.ToDisplayString() == IAsyncNodeManager)
            {
                return true;
            }
            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                if (iface.ToDisplayString() == IAsyncNodeManager)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
