// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;

namespace Boiler
{
    /// <summary>
    /// The factory for the node manager of the boilers.
    /// </summary>
    /// <remarks>
    /// Shows a node manager without a class of its own: a
    /// <see cref="FluentNodeManagerFactory"/> takes a definition that loads the Boiler
    /// model, starts the simulation of every boiler and adds a second boiler. With a
    /// server builder, pass the definition to <c>AddNodeManager</c> instead.
    /// </remarks>
    public class BoilerNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            return m_factory.CreateAsync(server, configuration, cancellationToken);
        }

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris => m_factory.NamespacesUris;

        /// <summary>
        /// Describes the address space.
        /// </summary>
        private static void Define(AddressSpaceDefinitionBuilder definition)
        {
            definition
                .AddNodes(static context => new NodeStateCollection().AddBoiler(context))
                // Upgrades each passive boiler and autostarts its simulation state machine.
                .OnInstanceOf<BoilerState>(
                    new ExpandedNodeId(ObjectTypes.BoilerType, Namespaces.Boiler),
                    static (hook, boiler) => StartSimulationAsync(
                        hook.SystemContext, boiler, hook.CancellationToken),
                    static parent => new BoilerState(parent),
                    includeSubtypes: false)
                .Configure(static (activation, cancellationToken) =>
                    CreateBoilerAsync(activation, 2, cancellationToken));
        }

        /// <summary>
        /// Creates a boiler and adds it to the address space.
        /// </summary>
        /// <param name="activation">The manager that is being activated.</param>
        /// <param name="unitNumber">The unit number for the boiler.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private static async ValueTask CreateBoilerAsync(
            AddressSpaceActivationContext activation,
            int unitNumber,
            CancellationToken cancellationToken)
        {
            var boiler = new BoilerState(null);

            string name = Utils.Format("Boiler #{0}", unitNumber);

            // The new nodes get counter identifiers in the boiler instance namespace,
            // which is the second one this manager owns. Deriving the factory from the one
            // of the manager keeps the NodeId policy the server was configured with.
            ushort instanceNamespaceIndex = activation.NamespaceIndexes[1];
            activation.NodeManager.NodeIdFactory = activation.NodeManager.NodeIdFactory
                .WithMode(NodeIdAssignmentMode.Counter)
                .WithDefaultNamespaceIndex(instanceNamespaceIndex);

            // A generated state object is born carrying its own type's NodeId,
            // and Create only replaces that when handed one. Passing the null
            // NodeId would leave this boiler sitting on BoilerType, so the
            // second boiler would overwrite the ObjectType in the index.
            // CreateInstance builds the subtree and then rebases the root and
            // its children onto fresh instance identifiers.
            activation.SystemContext.CreateInstance(
                boiler,
                new QualifiedName(name, instanceNamespaceIndex),
                new LocalizedText(name));

            NodeState folder = activation.NodeManager.FindPredefinedNode<NodeState>(
                ExpandedNodeId.ToNodeId(ObjectIds.Boilers, activation.SystemContext.NamespaceUris)!)!;

            folder.AddReference(Opc.Ua.ReferenceTypeIds.Organizes, false, boiler.NodeId);
            boiler.AddReference(Opc.Ua.ReferenceTypeIds.Organizes, true, folder.NodeId);

            string unitLabel = Utils.Format("{0}0", unitNumber);

            UpdateDisplayName(boiler.InputPipe!, unitLabel);
            UpdateDisplayName(boiler.Drum!, unitLabel);
            UpdateDisplayName(boiler.OutputPipe!, unitLabel);
            UpdateDisplayName(boiler.LevelController!, unitLabel);
            UpdateDisplayName(boiler.FlowController!, unitLabel);
            UpdateDisplayName(boiler.CustomController!, unitLabel);

            // The BoilerType instance hook autostarts the simulation state machine.
            await activation.Editor.AddNodeAsync(boiler, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Starts the simulation state machine of a boiler.
        /// </summary>
        private static async ValueTask StartSimulationAsync(
            ISystemContext context,
            BoilerState boiler,
            CancellationToken cancellationToken)
        {
            MethodState start = boiler.Simulation!.Start!;
            ArrayOf<Variant> inputArguments = [];
            List<Variant> outputArguments = [];
            var errors = new List<ServiceResult>();
            await start.CallAsync(
                context,
                boiler.NodeId,
                inputArguments,
                errors,
                outputArguments,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Updates the display name for an instance with the unit label name.
        /// </summary>
        /// <param name="instance">The instance to update.</param>
        /// <param name="unitLabel">The label to apply.</param>
        /// <remarks>This method assumes the DisplayName has the form NameX001 where X0 is the unit label placeholder.</remarks>
        private static void UpdateDisplayName(BaseInstanceState instance, string unitLabel)
        {
            LocalizedText displayName = instance.DisplayName;

            if (!displayName.IsNullOrEmpty)
            {
                string? text = displayName.Text;

                if (text != null)
                {
                    text = text.Replace("X0", unitLabel, StringComparison.Ordinal);
                }

                displayName = new LocalizedText(displayName.Locale, text);
            }

            instance.DisplayName = displayName;
        }

        private readonly FluentNodeManagerFactory m_factory = new(
            Define,
            Namespaces.Boiler,
            Namespaces.Boiler + "Instance");
    }
}
