// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Opc.Ua.Di.Server;
using Opc.Ua.Di.Server.Hosting;
using Opc.Ua.IA.Server;
using Opc.Ua.Server.Hosting;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Registers IA on the selected DI-owning server without adding a competing model producer.
    /// </summary>
    public static class OpcUaIaBuilderExtensions
    {
        /// <summary>
        /// Adds the IA model to an existing DI, Machinery or Robotics registration.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static IOpcUaServerBuilder AddIndustrialAutomation(this IOpcUaServerBuilder builder)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            return builder.AddDiModel<IaModelProvider>();
        }

        /// <summary>
        /// Configures IA bindings on the chosen owner after its models have loaded.
        /// </summary>
        /// <typeparam name="TNodeManager">The existing DI or companion namespace owner.</typeparam>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="builder"/> compares equal to <see langword="null"/>;
        /// <paramref name="configure"/> compares equal to <see langword="null"/>.
        /// </exception>
        /// <remarks>
        /// Resolve application providers through the setup context. Construct the bindings and
        /// register their nodes with the same manager that owns their parent.
        /// </remarks>
        public static IOpcUaServerBuilder ConfigureIndustrialAutomationFor<TNodeManager>(
            this IOpcUaServerBuilder builder,
            Func<IDiPostSetupContext, ValueTask> configure)
            where TNodeManager : DiNodeManager
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }
            return builder.AddIndustrialAutomation().ConfigureDevicesFor<TNodeManager>(configure);
        }
    }
}
