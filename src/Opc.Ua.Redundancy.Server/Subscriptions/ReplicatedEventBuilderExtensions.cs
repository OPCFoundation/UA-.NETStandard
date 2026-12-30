// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua.Redundancy;
using Opc.Ua.Server.Hosting;

namespace Opc.Ua.Redundancy.Server
{
    /// <summary>
    /// Registers delivery of authoritative events for a mirrored redundant server set.
    /// </summary>
    public static class ReplicatedEventBuilderExtensions
    {
        /// <summary>
        /// Installs the hosted authoritative feed using the enrolled store and the distributed writer election.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="builder"/> compares equal to <see langword="null"/>;
        /// <paramref name="sourceFactory"/> compares equal to <see langword="null"/>.
        /// </exception>
        /// <remarks>
        /// Configure Transparent or HotAndMirrored server redundancy and the built-in leadership ServiceLevel
        /// policy. Register a provider for the application's own event data and call
        /// <see cref="ReplicatedEventFeed.BindNotifier"/> or <see cref="ReplicatedEventFeed.BindCondition"/>
        /// when constructing the stable source nodes, before startup replay.
        /// </remarks>
        public static IOpcUaServerBuilder UseReplicatedEventReporting(
            this IOpcUaServerBuilder builder,
            Uuid groupId,
            Func<IServiceProvider, IReplicatedEventSource> sourceFactory)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (sourceFactory == null)
            {
                throw new ArgumentNullException(nameof(sourceFactory));
            }

            builder.Services.AddSingleton(sourceFactory);
            builder.Services.AddSingleton(sp => new ReplicatedEventFeed(
                sp.GetRequiredService<ServerRedundancyOptions>().Mode,
                groupId,
                sp.GetRequiredService<FreshnessProtectedKeyValueStore>(),
                sp.GetRequiredService<ILeaderElection>(),
                sp.GetRequiredService<IReplicatedEventSource>(),
                sp.GetRequiredService<IServiceLevelProvider>(),
                sp.GetRequiredService<ITelemetryContext>(),
                sp.GetService<TimeProvider>()));
            builder.Services.AddSingleton<IServerPreStartupTask>(sp => sp.GetRequiredService<ReplicatedEventFeed>());
            builder.Services.AddSingleton<IServerStartupTask>(sp => sp.GetRequiredService<ReplicatedEventFeed>());
            return builder;
        }
    }
}
