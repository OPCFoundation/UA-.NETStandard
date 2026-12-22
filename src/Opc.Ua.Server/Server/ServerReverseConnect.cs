// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The lifecycle of the reverse connect component of a server: created on first use,
    /// started with the server, stopped when it stops, reloaded with its configuration and
    /// disposed with it.
    /// </summary>
    /// <remarks>
    /// Start, stop and disposal change the state under the same lock, so a component created
    /// while the server is stopped is stopped, and one created during or after disposal is
    /// disposed: neither starts a timer.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "The owning server disposes the component through Close when it is disposed.")]
    internal sealed class ServerReverseConnect
    {
        /// <summary>
        /// Creates the reverse connect lifecycle of a server.
        /// </summary>
        /// <param name="isAcceptingConnections">Whether the server accepts connections.</param>
        /// <param name="createConnection">Opens a reverse connection to a client.</param>
        /// <param name="timeProvider">The time provider of the server.</param>
        /// <param name="logger">The logger of the server.</param>
        public ServerReverseConnect(
            Func<bool> isAcceptingConnections,
            Action<Uri, int> createConnection,
            TimeProvider timeProvider,
            ILogger logger)
        {
            m_isAcceptingConnections = isAcceptingConnections;
            m_createConnection = createConnection;
            m_timeProvider = timeProvider;
            m_logger = logger;
        }

        /// <summary>
        /// The component, or <c>null</c> while nothing created it.
        /// </summary>
        public ReverseConnectService? Current => Volatile.Read(ref m_reverseConnect);

        /// <summary>
        /// Gets the component, creating it on first use.
        /// </summary>
        public ReverseConnectService GetOrCreate()
        {
            ReverseConnectService? reverseConnect = Volatile.Read(ref m_reverseConnect);
            if (reverseConnect is not null)
            {
                return reverseConnect;
            }
            // Start, stop and disposal change the state under the same lock, so a
            // component created while the server is stopped is stopped, and one created
            // during or after disposal is disposed: neither starts a timer.
            lock (m_reverseConnectLock)
            {
                reverseConnect = m_reverseConnect;
                if (reverseConnect is not null)
                {
                    return reverseConnect;
                }
                // the component is complete before it is published; the lock release
                // orders the publication after its construction.
                m_reverseConnect = new ReverseConnectService(
                    m_isAcceptingConnections,
                    m_createConnection,
                    m_timeProvider,
                    m_logger);
                if (m_reverseConnectClosed)
                {
                    m_reverseConnect.Dispose();
                }
                else if (m_reverseConnectStopped)
                {
                    m_reverseConnect.Stop();
                }
                return m_reverseConnect;
            }
        }

        /// <summary>
        /// Starts reverse connect when the server is started: when the component exists
        /// or the configuration has a reverse connect section.
        /// </summary>
        public void Start(ApplicationConfiguration configuration)
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectStopped = false;
                ReverseConnectService? reverseConnect = configuration.ServerConfiguration?.ReverseConnect != null
                    ? GetOrCreate()
                    : m_reverseConnect;
                reverseConnect?.Start(configuration);
            }
        }

        /// <summary>
        /// Stops reverse connect when the server stops; a component created later
        /// starts stopped, until the server starts again.
        /// </summary>
        public void Stop()
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectStopped = true;
                m_reverseConnect?.Stop();
            }
        }

        /// <summary>
        /// Disposes reverse connect when the server is disposed; a component created
        /// later is disposed too.
        /// </summary>
        public void Close()
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectClosed = true;
                m_reverseConnect?.Dispose();
            }
        }

        /// <summary>
        /// Applies a reloaded configuration to reverse connect.
        /// </summary>
        public void Reload(ApplicationConfiguration configuration)
        {
            ReverseConnectService? reverseConnect = configuration.ServerConfiguration?.ReverseConnect != null
                ? GetOrCreate()
                : Volatile.Read(ref m_reverseConnect);
            reverseConnect?.Reload(configuration);
        }

        private readonly Func<bool> m_isAcceptingConnections;
        private readonly Action<Uri, int> m_createConnection;
        private readonly TimeProvider m_timeProvider;
        private readonly ILogger m_logger;
        private ReverseConnectService? m_reverseConnect;
        private readonly Lock m_reverseConnectLock = new();
        private bool m_reverseConnectStopped;
        private bool m_reverseConnectClosed;
    }
}
