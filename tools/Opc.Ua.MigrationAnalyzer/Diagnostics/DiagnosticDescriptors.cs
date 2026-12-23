// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Opc.Ua.MigrationAnalyzer.Diagnostics
{
    /// <summary>
    /// Centralised registry of every <see cref="DiagnosticDescriptor"/> shipped
    /// by the OPC UA migration analyzer package. Descriptors are created once
    /// and shared by analyzers and tests, so message text and severity stay
    /// consistent across the codebase.
    /// </summary>
    /// <remarks>
    /// The 1.5.378 to 2.0 rules were removed in 2.1 (see <see cref="DiagnosticIds"/>).
    /// Add a descriptor per 2.0 to 2.1 rule with <see cref="Create"/>.
    /// </remarks>
    internal static class DiagnosticDescriptors
    {
        /// <summary>UA0032: obsolete address space helper.</summary>
        public static readonly DiagnosticDescriptor UA0032_ObsoleteAddressSpaceHelper = Create(
            DiagnosticIds.UA0032,
            "Obsolete address space helper",
            "'{0}' is obsolete. Use {1}.",
            DiagnosticSeverity.Warning,
            "The address space helpers of AsyncCustomNodeManager (AddPredefinedNodeAsync, AddNodeAsync, " +
            "CreateNodeAsync, DeleteNodeAsync, AddNode, ReplacePredefinedInstanceSubtypeAsync, ...) forward to " +
            "the address space editor (AsyncCustomNodeManager.AddressSpace) in 2.1. Call the editor directly.");

        /// <summary>UA0033: override of a removed activation virtual.</summary>
        public static readonly DiagnosticDescriptor UA0033_RemovedActivationOverride = Create(
            DiagnosticIds.UA0033,
            "Override of a removed address space activation method",
            "'{0}' is no longer a virtual activation method in 2.1: {1}",
            DiagnosticSeverity.Warning,
            "In 2.1 a node manager describes its address space in DefineAddressSpace(AddressSpaceDefinitionBuilder) " +
            "and the host activates it with a non-virtual CreateAddressSpaceAsync. LoadPredefinedNodesAsync, " +
            "CreateAddressSpaceAsync, AddBehaviourToPredefinedNodeAsync and the registration observers can no " +
            "longer be overridden.");

        /// <summary>UA0034: call of a removed address space helper without a forwarder.</summary>
        public static readonly DiagnosticDescriptor UA0034_RemovedAddressSpaceHelper = Create(
            DiagnosticIds.UA0034,
            "Removed address space helper",
            "'{0}' was removed in 2.1: {1}",
            DiagnosticSeverity.Warning,
            "These node manager helpers belonged to the 2.0 activation overrides and have no 2.1 forwarder. " +
            "Describe the address space in DefineAddressSpace and change it at runtime through " +
            "AsyncCustomNodeManager.AddressSpace.");

        /// <summary>
        /// Create a descriptor in the migration category with a help link to
        /// the migration guide.
        /// </summary>
        internal static DiagnosticDescriptor Create(
            string id,
            string title,
            string messageFormat,
            DiagnosticSeverity defaultSeverity,
            string description)
        {
            return new DiagnosticDescriptor(
                id: id,
                title: title,
                messageFormat: messageFormat,
                category: DiagnosticIds.Category,
                defaultSeverity: defaultSeverity,
                isEnabledByDefault: true,
                description: description,
                helpLinkUri: DiagnosticIds.HelpLinkFor(id));
        }
    }
}
