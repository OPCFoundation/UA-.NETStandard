// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Tests
{
    /// <summary>
    /// Counts the connections made to a loopback port. Every request is answered
    /// with "404 Not Found", so nothing enters a URL cache of the operating system.
    /// </summary>
    public sealed class LoopbackConnectionCounter : IAsyncDisposable
    {
        /// <summary>
        /// Starts listening on a free loopback port.
        /// </summary>
        public LoopbackConnectionCounter()
        {
            m_listener = new TcpListener(IPAddress.Loopback, 0);
            m_listener.Start();
            Authority = "127.0.0.1:" + ((IPEndPoint)m_listener.LocalEndpoint).Port;
            m_acceptLoop = Task.Run(AcceptAsync);
        }

        /// <summary>
        /// The host and port of the listener, for use in a URL.
        /// </summary>
        public string Authority { get; }

        /// <summary>
        /// The number of connections accepted so far.
        /// </summary>
        public int Connections => Volatile.Read(ref m_connections);

        /// <summary>
        /// Returns whether a connection arrives within <paramref name="timeout"/>.
        /// </summary>
        public async Task<bool> WaitForConnectionAsync(TimeSpan timeout)
        {
            await Task.WhenAny(m_connected.Task, Task.Delay(timeout)).ConfigureAwait(false);
            return Connections > 0;
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
#if NET
            m_listener.Dispose();
#else
            m_listener.Stop();
#endif
            await m_acceptLoop.ConfigureAwait(false);
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await m_listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException or
                    InvalidOperationException)
                {
                    return;
                }
                Interlocked.Increment(ref m_connections);
                m_connected.TrySetResult(true);
                using (client)
                {
                    await RespondAsync(client).ConfigureAwait(false);
                }
            }
        }

        private static async Task RespondAsync(TcpClient client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[4096];
                await Task.WhenAny(
                    stream.ReadAsync(buffer, 0, buffer.Length),
                    Task.Delay(1000)).ConfigureAwait(false);
                byte[] response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
#if NET
                await stream.WriteAsync(response).ConfigureAwait(false);
#else
                await stream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
#endif
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // the peer gave up; the connection has been counted.
            }
        }

        private readonly TcpListener m_listener;
        private readonly Task m_acceptLoop;

        private readonly TaskCompletionSource<bool> m_connected =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int m_connections;
    }
}
