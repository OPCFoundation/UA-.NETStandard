// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Di.Server;
using Opc.Ua.Machinery;
using Opc.Ua.Machinery.Server;
using Opc.Ua.PlasticsRubber.Server;
using Opc.Ua.Server.Hosting;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Hosts common plastics/rubber capabilities standalone or in an existing Machinery owner.
    /// </summary>
    public static class OpcUaPlasticsRubberServerExtensions
    {
        /// <summary>
        /// Creates one Machinery owner and adds the common model to it.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static IOpcUaServerBuilder AddPlasticsRubber(
            this IOpcUaServerBuilder builder,
            Action<MachineryServerOptions>? configure = null)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            return builder.AddMachinery(options =>
            {
                options.Parts = MachineryParts.BuildingBlocks;
                options.InstanceNamespaceUri = "urn:opcua-netstandard:plastics-rubber:instances";
                configure?.Invoke(options);
            }).AddPlasticsRubberToMachinery();
        }

        /// <summary>
        /// Adds common types without registering a second DI or Machinery manager.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static IOpcUaServerBuilder AddPlasticsRubberToMachinery(this IOpcUaServerBuilder builder)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (!builder.Services.Any(service => service.ServiceType == typeof(MachineryNodeManagerFactory)))
            {
                throw new InvalidOperationException("Register AddMachinery before AddPlasticsRubberToMachinery.");
            }
            return builder.AddMachineryModel<PlasticsRubberModelProvider>();
        }

        /// <summary>
        /// Configures common capabilities on the stock owner using an explicitly registered access policy.
        /// </summary>
        public static IOpcUaServerBuilder ConfigurePlasticsRubber(
            this IOpcUaServerBuilder builder,
            Func<PlasticsRubberRuntime, CancellationToken, ValueTask> configure)
        {
            return builder.ConfigurePlasticsRubberFor<MachineryNodeManager>(configure);
        }

        /// <summary>
        /// Configures common capabilities on the selected existing DI/Machinery owner.
        /// </summary>
        /// <typeparam name="TNodeManager">The existing address-space owner type.</typeparam>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="builder"/> compares equal to <see langword="null"/>;
        /// <paramref name="configure"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static IOpcUaServerBuilder ConfigurePlasticsRubberFor<TNodeManager>(
            this IOpcUaServerBuilder builder,
            Func<PlasticsRubberRuntime, CancellationToken, ValueTask> configure)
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
            return builder.ConfigureMachineryFor<TNodeManager>((context, ct) => configure(
                new PlasticsRubberRuntime(
                    context.Manager,
                    context.GetRequiredService<IPlasticsRubberAccessPolicy>()),
                ct));
        }
    }
}
