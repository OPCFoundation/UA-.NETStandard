// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// Creates a <see cref="StandardServer"/> that resolves its components from the
    /// container.
    /// </summary>
    internal sealed class DefaultOpcUaServerFactory : IOpcUaServerFactory
    {
        public DefaultOpcUaServerFactory(IServiceProvider services)
        {
            m_services = services ?? throw new ArgumentNullException(nameof(services));
        }

        public StandardServer CreateServer(ITelemetryContext telemetry, TimeProvider timeProvider)
        {
            var server = new StandardServer(telemetry, timeProvider);
            server.UseServices(m_services);
            return server;
        }

        private readonly IServiceProvider m_services;
    }
}
