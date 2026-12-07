// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Adds fluent configure steps to an <see cref="AddressSpaceDefinitionBuilder"/>.
    /// </summary>
    public static class FluentAddressSpaceDefinitionExtensions
    {
        /// <summary>
        /// Adds a configure step that wires the address space through the
        /// activation's fluent builder. The manager must derive from
        /// <see cref="FluentNodeManagerBase"/>.
        /// </summary>
        /// <param name="definition">The definition builder.</param>
        /// <param name="configure">The synchronous wiring.</param>
        /// <returns>The definition builder.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public static AddressSpaceDefinitionBuilder ConfigureFluent(
            this AddressSpaceDefinitionBuilder definition,
            Action<INodeManagerBuilder> configure)
        {
            if (definition == null)
            {
                throw new ArgumentNullException(nameof(definition));
            }
            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }
            return definition.Configure((activation, _) =>
            {
                configure(GetBuilder(activation));
                return default;
            });
        }

        /// <summary>
        /// Adds an awaitable configure step that wires the address space through the
        /// activation's fluent builder. The manager must derive from
        /// <see cref="FluentNodeManagerBase"/>.
        /// </summary>
        /// <param name="definition">The definition builder.</param>
        /// <param name="configure">The wiring.</param>
        /// <returns>The definition builder.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public static AddressSpaceDefinitionBuilder ConfigureFluent(
            this AddressSpaceDefinitionBuilder definition,
            Func<INodeManagerBuilder, CancellationToken, ValueTask> configure)
        {
            if (definition == null)
            {
                throw new ArgumentNullException(nameof(definition));
            }
            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }
            return definition.Configure(
                (activation, cancellationToken) => configure(GetBuilder(activation), cancellationToken));
        }

        private static NodeManagerBuilder GetBuilder(AddressSpaceActivationContext activation)
        {
            if (activation.NodeManager is FluentNodeManagerBase fluent)
            {
                return fluent.ActivationBuilder;
            }
            throw ServiceResultException.Create(
                StatusCodes.BadConfigurationError,
                "A fluent configure step requires the node manager to derive from FluentNodeManagerBase; " +
                "'{0}' does not.",
                activation.NodeManager.GetType().Name);
        }
    }
}
