// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Historian
{
    /// <summary>
    /// Installs a populated <c>HistoricalDataConfigurationType</c>
    /// companion object under a historizing variable (Part 11 §5.2.3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The companion object is created via the source-generated
    /// <c>HistoricalDataConfigurationStateActivator</c>, populated from
    /// the per-node <see cref="HistorianNodeCapabilities"/> reported by
    /// the bound <see cref="IHistorianProvider"/>, and attached to the
    /// variable via <c>HasHistoricalConfiguration</c> reference.
    /// </para>
    /// <para>
    /// This utility is opt-in: server implementers call it explicitly
    /// once a historizing variable is registered with a provider. There
    /// is no global "auto-install" hook because the dispatcher does not
    /// own the address space.
    /// </para>
    /// </remarks>
    public static class HistoricalDataConfigurationInstaller
    {
        /// <summary>
        /// Ensures that <paramref name="variable"/> has an attached
        /// <c>HistoricalDataConfigurationType</c> child populated from
        /// <paramref name="provider"/>'s per-node capabilities. Idempotent:
        /// when an existing configuration child is already present, the
        /// utility refreshes the value-bearing properties but does not
        /// add new children.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public static async ValueTask<HistoricalDataConfigurationState> EnsureInstalledAsync(
            ISystemContext context,
            BaseVariableState variable,
            IHistorianProvider provider,
            CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }

            HistorianNodeCapabilities capabilities = await provider
                .GetCapabilitiesAsync(variable.NodeId, cancellationToken)
                .ConfigureAwait(false);
            return EnsureInstalled(context, variable, capabilities);
        }

        /// <summary>
        /// Ensures that <paramref name="variable"/> has a configuration populated from the
        /// capabilities.
        /// </summary>
        internal static HistoricalDataConfigurationState EnsureInstalled(
            ISystemContext context,
            BaseVariableState variable,
            HistorianNodeCapabilities capabilities)
        {
            HistoricalDataConfigurationState? config = FindExistingConfiguration(context, variable);
            if (config == null)
            {
                var browseName = new QualifiedName(BrowseNames.HAConfiguration);
                config = context.CreateInstanceOfHistoricalDataConfigurationType(variable, browseName);

                // A freshly created instance still carries the type's NodeId; assign a
                // unique instance NodeId via the node manager's factory before wiring the
                // HasHistoricalConfiguration reference, otherwise the reference targets the
                // HistoricalDataConfigurationType node instead of this instance. Mandatory
                // children (Stepped, AggregateConfiguration, ...) are materialised with the
                // type's shared NodeIds too, so assign the whole subtree to avoid collisions
                // when more than one variable installs a configuration object.
                if (context.NodeIdFactory != null)
                {
                    config.NodeId = context.NodeIdFactory.New(context, config);
                    AssignInstanceNodeIds(context, context.NodeIdFactory, config);
                }
                else
                {
                    AssignGeneratedNodeIds(
                        context,
                        config,
                        variable.NodeId.NamespaceIndex);
                }

                variable.AddReference(ReferenceTypeIds.HasHistoricalConfiguration, false, config.NodeId);
                config.AddReference(ReferenceTypeIds.HasHistoricalConfiguration, true, variable.NodeId);
                variable.AddChild(config);
            }

            PopulateProperties(context, config, capabilities);
            return config;
        }

        /// <summary>
        /// Replaces the capabilities a configuration was populated from. A property that only the
        /// replaced ones set gets its default value.
        /// </summary>
        internal static void Replace(
            ISystemContext context,
            HistoricalDataConfigurationState config,
            HistorianNodeCapabilities replaced,
            HistorianNodeCapabilities capabilities)
        {
            PopulateProperties(context, config, capabilities, replaced);
        }

        private static void PopulateProperties(
            ISystemContext context,
            HistoricalDataConfigurationState config,
            HistorianNodeCapabilities capabilities,
            HistorianNodeCapabilities? replaced = null)
        {
            if (config.Stepped == null || config.AggregateConfiguration == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    "HistoricalDataConfigurationType is missing mandatory children.");
            }
            config.Stepped.Value = capabilities.Stepped;
            bool hasExceptionConfiguration = IsSet(
                values => values.ExceptionDeviation.HasValue || values.ExceptionDeviationFormat.HasValue);
            config
                .AddDefinition(context,
                    IsSet(values => !string.IsNullOrEmpty(values.Definition)),
                    c => c.Value = capabilities.Definition ?? string.Empty)
                .AddMaxTimeInterval(context,
                    IsSet(values => values.MaxTimeInterval > 0),
                    c => c.Value = capabilities.MaxTimeInterval)
                .AddMinTimeInterval(context,
                    IsSet(values => values.MinTimeInterval > 0),
                    c => c.Value = capabilities.MinTimeInterval)
                .AddExceptionDeviation(context,
                    hasExceptionConfiguration,
                    c => c.Value = capabilities.ExceptionDeviation.GetValueOrDefault())
                .AddExceptionDeviationFormat(context,
                    hasExceptionConfiguration,
                    c => c.Value = capabilities.ExceptionDeviationFormat.GetValueOrDefault())
                .AddMaxTimeStoredValues(context,
                    IsSet(values => values.MaxTimeStoredValues > 0),
                    c => c.Value = capabilities.MaxTimeStoredValues)
                .AddMaxCountStoredValues(context,
                    IsSet(values => values.MaxCountStoredValues > 0),
                    c => c.Value = capabilities.MaxCountStoredValues)
                .AddStartOfArchive(context,
                    IsSet(values => values.StartOfArchive != DateTimeUtc.MinValue),
                    c => c.Value = capabilities.StartOfArchive)
                .AddStartOfOnlineArchive(context,
                    IsSet(values => values.StartOfOnlineArchive != DateTimeUtc.MinValue),
                    c => c.Value = capabilities.StartOfOnlineArchive)
                .AddServerTimestampSupported(context,
                    true,
                    c => c.Value = capabilities.ServerTimestampSupported);
            config.ServerTimestampSupported?.Value = capabilities.ServerTimestampSupported;

            // Populate the mandatory AggregateConfiguration child so a client
            // that reads it under UseServerCapabilitiesDefaults=true sees the
            // same configuration the server computes aggregates with. The type
            // materialises this child with all-zero defaults, which is both an
            // invalid AggregateConfiguration (PercentDataGood < 100 -
            // PercentDataBad) and inconsistent with the server's actual defaults,
            // so a client reproducing the server's results would diverge on
            // partial intervals (Part 11 §5.2.3 / Part 13 §4.2.1.2).
            AggregateConfiguration aggregateDefaults = capabilities.DefaultAggregateConfiguration;
            config.AggregateConfiguration.PercentDataGood?.Value = aggregateDefaults.PercentDataGood;
            config.AggregateConfiguration.PercentDataBad?.Value = aggregateDefaults.PercentDataBad;
            config.AggregateConfiguration.TreatUncertainAsBad?.Value
                = aggregateDefaults.TreatUncertainAsBad;
            config.AggregateConfiguration.UseSlopedExtrapolation?.Value
                = aggregateDefaults.UseSlopedExtrapolation;

            bool IsSet(Predicate<HistorianNodeCapabilities> isSet)
            {
                return isSet(capabilities) || (replaced != null && isSet(replaced));
            }
        }

        private static HistoricalDataConfigurationState? FindExistingConfiguration(
            ISystemContext context, BaseVariableState variable)
        {
            // Walk the directly-attached children rather than relying on
            // address-space lookups (the companion may not yet be added).
            var browseName = new QualifiedName(BrowseNames.HAConfiguration);
            return variable.FindChild(context, browseName) as HistoricalDataConfigurationState;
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
