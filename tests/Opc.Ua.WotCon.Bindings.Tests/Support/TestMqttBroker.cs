// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
#if NETFRAMEWORK
using MQTTnet;
#endif
using MQTTnet.Server;

namespace Opc.Ua.WotCon.Bindings.Tests.Support
{
    /// <summary>
    /// Starts the MQTTnet broker for real loopback tests on both supported package versions.
    /// </summary>
    internal static class TestMqttBroker
    {
        /// <summary>
        /// Selects an unused IPv4 loopback port.
        /// </summary>
        internal static int FreePort()
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        /// <summary>
        /// Starts a loopback-only broker, using TLS only when a server certificate is provided.
        /// </summary>
        internal static async Task<MqttServer> StartBrokerAsync(
            int port,
            Func<ValidatingConnectionEventArgs, Task>? validateConnection = null,
            X509Certificate2? certificate = null)
        {
            var builder = new MqttServerOptionsBuilder();
            if (certificate is null)
            {
                builder.WithDefaultEndpoint()
                    .WithDefaultEndpointPort(port)
                    .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                    .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback);
            }
            else
            {
                builder.WithoutDefaultEndpoint()
                    .WithEncryptedEndpoint()
                    .WithEncryptedEndpointPort(port)
                    .WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback)
                    .WithEncryptedEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
                    .WithEncryptionCertificate(certificate);
            }
            MqttServerOptions options = builder.Build();
#if NETFRAMEWORK
            MqttServer broker = new MqttFactory().CreateMqttServer(options);
#else
            MqttServer broker = new MqttServerFactory().CreateMqttServer(options);
#endif
            try
            {
                if (validateConnection is not null)
                {
                    broker.ValidatingConnectionAsync += validateConnection;
                }
                await broker.StartAsync().ConfigureAwait(false);
                return broker;
            }
            catch
            {
                broker.Dispose();
                throw;
            }
        }
    }
}
