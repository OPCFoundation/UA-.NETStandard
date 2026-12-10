// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// Creates a custom server type with the container, and lets it resolve its
    /// components from the container.
    /// </summary>
    /// <typeparam name="TServer">The server type.</typeparam>
    internal sealed class ActivatorOpcUaServerFactory<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TServer>
        : IOpcUaServerFactory
        where TServer : StandardServer
    {
        public ActivatorOpcUaServerFactory(IServiceProvider services)
        {
            m_services = services ?? throw new ArgumentNullException(nameof(services));
        }

        public StandardServer CreateServer(ITelemetryContext telemetry, TimeProvider timeProvider)
        {
            TServer server = ActivatorUtilities.CreateInstance<TServer>(m_services, telemetry, timeProvider);
            server.UseServices(m_services);
            return server;
        }

        private readonly IServiceProvider m_services;
    }
}
