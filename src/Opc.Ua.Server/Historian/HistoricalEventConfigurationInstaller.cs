// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Historian
{
    /// <summary>
    /// Installs a populated <c>HistoricalEventConfigurationType</c>
    /// companion object under a historical event notifier.
    /// </summary>
    public static class HistoricalEventConfigurationInstaller
    {
        /// <summary>
        /// Ensures that <paramref name="notifier"/> has a historical event
        /// configuration populated from <paramref name="provider"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public static async ValueTask<HistoricalEventConfigurationState>
            EnsureInstalledAsync(
                ISystemContext context,
                BaseObjectState notifier,
                IHistorianProvider provider,
                CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (notifier == null)
            {
                throw new ArgumentNullException(nameof(notifier));
            }
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }

            HistorianNodeCapabilities capabilities = await provider
                .GetCapabilitiesAsync(notifier.NodeId, cancellationToken)
                .ConfigureAwait(false);
            return EnsureInstalled(context, notifier, capabilities);
        }

        /// <summary>
        /// Ensures that <paramref name="notifier"/> has a configuration populated from the
        /// capabilities.
        /// </summary>
        internal static HistoricalEventConfigurationState EnsureInstalled(
            ISystemContext context,
            BaseObjectState notifier,
            HistorianNodeCapabilities capabilities)
        {
            HistoricalEventConfigurationState? configuration =
                FindExistingConfiguration(context, notifier);
            if (configuration == null)
            {
                configuration = context.CreateInstanceOfHistoricalEventConfigurationType(
                    notifier,
                    new QualifiedName(BrowseNames.HAConfiguration));
                if (context.NodeIdFactory != null)
                {
                    configuration.NodeId = context.NodeIdFactory.New(
                        context,
                        configuration);
                    AssignInstanceNodeIds(
                        context,
                        context.NodeIdFactory,
                        configuration);
                }
                else
                {
                    AssignGeneratedNodeIds(
                        context,
                        configuration,
                        notifier.NodeId.NamespaceIndex);
                }

                notifier.AddReference(
                    ReferenceTypeIds.HasHistoricalConfiguration,
                    false,
                    configuration.NodeId);
                configuration.AddReference(
                    ReferenceTypeIds.HasHistoricalConfiguration,
                    true,
                    notifier.NodeId);
                notifier.AddChild(configuration);
            }

            PopulateProperties(context, configuration, capabilities);
            ListEventTypes(context, configuration, capabilities);
            return configuration;
        }

        /// <summary>
        /// Replaces the capabilities a published configuration was populated from. A property that only
        /// the replaced ones set gets its default value. The event types refer back to the
        /// configuration, so their references change in the address space.
        /// </summary>
        internal static async ValueTask ReplaceAsync(
            ISystemContext context,
            HistoricalEventConfigurationState configuration,
            HistorianNodeCapabilities replaced,
            HistorianNodeCapabilities capabilities,
            IAddressSpaceEditor? addressSpace)
        {
            PopulateProperties(context, configuration, capabilities, replaced);
            if (addressSpace == null)
            {
                ListEventTypes(context, configuration, capabilities);
                return;
            }
            FolderState eventTypes = GetEventTypes(configuration);
            (List<NodeId> added, List<ExpandedNodeId> removed) = CompareEventTypes(context, eventTypes, capabilities);
            foreach (ExpandedNodeId eventType in removed)
            {
                _ = await addressSpace.RemoveReferenceAsync(
                    eventTypes.NodeId,
                    ReferenceTypeIds.Organizes,
                    false,
                    ExpandedNodeId.ToNodeId(eventType, context.NamespaceUris)).ConfigureAwait(false);
            }
            foreach (NodeId eventType in added)
            {
                try
                {
                    await addressSpace.AddReferenceAsync(
                        eventTypes.NodeId, ReferenceTypeIds.Organizes, false, eventType).ConfigureAwait(false);
                }
                catch (ServiceResultException exception) when (exception.StatusCode == StatusCodes.BadNodeIdUnknown)
                {
                    // listed like a type the server does not have when the configuration is created.
                    eventTypes.AddReference(ReferenceTypeIds.Organizes, false, eventType);
                }
            }
        }

        private static void PopulateProperties(
            ISystemContext context,
            HistoricalEventConfigurationState configuration,
            HistorianNodeCapabilities capabilities,
            HistorianNodeCapabilities? replaced = null)
        {
            configuration
                .AddStartOfArchive(
                    context,
                    IsSet(values => values.StartOfArchive != DateTimeUtc.MinValue),
                    property => property.Value = capabilities.StartOfArchive)
                .AddStartOfOnlineArchive(
                    context,
                    IsSet(values => values.StartOfOnlineArchive != DateTimeUtc.MinValue),
                    property => property.Value = capabilities.StartOfOnlineArchive)
                .AddSortByEventFields(
                    context,
                    IsSet(values => !values.SortByEventFields.IsEmpty),
                    property => property.Value = capabilities.SortByEventFields);

            bool IsSet(Predicate<HistorianNodeCapabilities> isSet)
            {
                return isSet(capabilities) || (replaced != null && isSet(replaced));
            }
        }

        /// <summary>
        /// Lists the event types in a configuration that is not published: the event types get their
        /// references when it is.
        /// </summary>
        private static void ListEventTypes(
            ISystemContext context,
            HistoricalEventConfigurationState configuration,
            HistorianNodeCapabilities capabilities)
        {
            FolderState eventTypes = GetEventTypes(configuration);
            (List<NodeId> added, List<ExpandedNodeId> removed) = CompareEventTypes(context, eventTypes, capabilities);
            foreach (ExpandedNodeId eventType in removed)
            {
                eventTypes.RemoveReference(ReferenceTypeIds.Organizes, false, eventType);
            }
            foreach (NodeId eventType in added)
            {
                eventTypes.AddReference(ReferenceTypeIds.Organizes, false, eventType);
            }
        }

        private static FolderState GetEventTypes(HistoricalEventConfigurationState configuration)
        {
            return configuration.EventTypes ??
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    "HistoricalEventConfigurationType is missing its mandatory EventTypes folder.");
        }

        /// <summary>
        /// The event types the folder does not list yet, and those it still lists.
        /// </summary>
        private static (List<NodeId> Added, List<ExpandedNodeId> Removed) CompareEventTypes(
            ISystemContext context,
            FolderState eventTypes,
            HistorianNodeCapabilities capabilities)
        {
            var configuredTypes = new HashSet<NodeId>();
            for (int i = 0; i < capabilities.EventTypes.Count; i++)
            {
                NodeId eventType = capabilities.EventTypes[i];
                if (!eventType.IsNull)
                {
                    configuredTypes.Add(eventType);
                }
            }
            var removed = new List<ExpandedNodeId>();
            var references = new List<IReference>();
            eventTypes.GetReferences(context, references);
            for (int i = 0; i < references.Count; i++)
            {
                IReference reference = references[i];
                if (!reference.IsInverse &&
                    reference.ReferenceTypeId == ReferenceTypeIds.Organizes)
                {
                    var target = ExpandedNodeId.ToNodeId(
                        reference.TargetId,
                        context.NamespaceUris);
                    if (!target.IsNull && !configuredTypes.Contains(target))
                    {
                        removed.Add(reference.TargetId);
                    }
                }
            }
            var added = new List<NodeId>();
            foreach (NodeId eventType in configuredTypes)
            {
                if (!eventTypes.ReferenceExists(ReferenceTypeIds.Organizes, false, eventType))
                {
                    added.Add(eventType);
                }
            }
            return (added, removed);
        }

        private static HistoricalEventConfigurationState? FindExistingConfiguration(
            ISystemContext context,
            BaseObjectState notifier)
        {
            return notifier.FindChild(
                context,
                new QualifiedName(BrowseNames.HAConfiguration)) as
                HistoricalEventConfigurationState;
        }

        private static void AssignInstanceNodeIds(
            ISystemContext context,
            INodeIdFactory nodeIdFactory,
            NodeState node)
        {
            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                child.NodeId = nodeIdFactory.New(context, child);
                AssignInstanceNodeIds(context, nodeIdFactory, child);
            }
        }

        private static void AssignGeneratedNodeIds(
            ISystemContext context,
            NodeState node,
            ushort namespaceIndex)
        {
            node.NodeId = new NodeId(Guid.NewGuid(), namespaceIndex);
            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                AssignGeneratedNodeIds(context, child, namespaceIndex);
            }
        }
    }
}
