// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// The array overloads of Stream.ReadAsync/WriteAsync also exist on net48.
#pragma warning disable CA1835

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// A loopback TCP forwarder between a client and a server that can
    /// simulate a network break: <see cref="Break"/> drops every open
    /// connection and refuses new ones until <see cref="Restore"/>.
    /// </summary>
    internal sealed class NetworkBreakProxy : IAsyncDisposable
    {
        private readonly TcpListener m_listener;
        private readonly int m_upstreamPort;
        private readonly CancellationTokenSource m_cts = new();
        private readonly List<(TcpClient Client, TcpClient Upstream)> m_connections = [];
        private readonly Task m_acceptLoop;
        private volatile bool m_broken;

        public NetworkBreakProxy(int upstreamPort)
        {
            m_upstreamPort = upstreamPort;
            m_listener = new TcpListener(IPAddress.Loopback, 0);
            m_listener.Start();
            Port = ((IPEndPoint)m_listener.LocalEndpoint).Port;
            m_acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        public int ActiveConnections
        {
            get
            {
                lock (m_connections)
                {
                    return m_connections.Count;
                }
            }
        }

        /// <summary>
        /// Drops all connections and refuses new ones.
        /// </summary>
        public void Break()
        {
            m_broken = true;
            lock (m_connections)
            {
                foreach ((TcpClient client, TcpClient upstream) in m_connections)
                {
                    Abort(client);
                    Abort(upstream);
                }
                m_connections.Clear();
            }
        }

        /// <summary>
        /// Accepts and forwards connections again.
        /// </summary>
        public void Restore()
        {
            m_broken = false;
        }

        public async ValueTask DisposeAsync()
        {
            m_cts.Cancel();
            m_listener.Stop();
#if NET
            m_listener.Dispose();
#endif
            Break();
            try
            {
                await m_acceptLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // the loop ends with the listener
            }
            m_cts.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!m_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await m_listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception) when (m_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException)
                {
                    continue;
                }
                if (m_broken)
                {
                    Abort(client);
                    continue;
                }
                _ = ForwardAsync(client);
            }
        }

        private async Task ForwardAsync(TcpClient client)
        {
            var upstream = new TcpClient { NoDelay = true };
            try
            {
                await upstream.ConnectAsync(IPAddress.Loopback, m_upstreamPort).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                Abort(client);
                upstream.Dispose();
                return;
            }
            client.NoDelay = true;
            lock (m_connections)
            {
                if (m_broken)
                {
                    Abort(client);
                    Abort(upstream);
                    return;
                }
                m_connections.Add((client, upstream));
            }
            try
            {
                await Task.WhenAll(
                    PumpAsync(client, upstream),
                    PumpAsync(upstream, client)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // a broken connection ends the pumps
            }
            finally
            {
                lock (m_connections)
                {
                    m_connections.Remove((client, upstream));
                }
                Abort(client);
                Abort(upstream);
            }
        }

        private static async Task PumpAsync(TcpClient source, TcpClient target)
        {
            NetworkStream from = source.GetStream();
            NetworkStream to = target.GetStream();
            byte[] buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    int read = await from.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }
                    await to.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                }
            }
            finally
            {
                target.Client.Shutdown(SocketShutdown.Send);
            }
        }

        private static void Abort(TcpClient client)
        {
            try
            {
                client.Client.LingerState = new LingerOption(true, 0);
                client.Close();
            }
            catch (Exception)
            {
                // already closed
            }
        }
    }
}
