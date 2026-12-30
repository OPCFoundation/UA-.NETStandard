// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Creates the nodes of namespace 0 and the encodeable types on other threads while a hosted
    /// server still reads its configuration and checks its certificates.
    /// </summary>
    /// <remarks>
    /// The nodes do not depend on the server: namespace 0 has the same index in every namespace
    /// table. Node states are mutable, so one instance serves exactly one server and hands its nodes
    /// out once. It is only an optimization: whoever does not get the nodes creates them.
    /// </remarks>
    internal sealed class StandardNodePreload
    {
        internal StandardNodePreload(Task<NodeStateCollection?>? nodes)
        {
            m_nodes = nodes;
        }

        /// <summary>
        /// Starts the work, unless there is only one processor to do it.
        /// </summary>
        /// <param name="telemetry">The telemetry context of the server that gets the nodes.</param>
        /// <param name="includeNodes">
        /// <c>false</c> if a component that does not take the nodes creates the server node manager.
        /// </param>
        /// <returns>The started work, or <c>null</c> without a second processor.</returns>
        public static StandardNodePreload? Start(ITelemetryContext telemetry, bool includeNodes = true)
        {
            if (Environment.ProcessorCount < 2)
            {
                return null;
            }
            _ = RunOnOwnThread(LoadEncodeableTypes);
            return new StandardNodePreload(
                includeNodes ? RunOnOwnThread(() => CreateNodes(telemetry)) : null);
        }

        /// <summary>
        /// Runs the work on a thread of its own. With two processors the thread pool starts with two
        /// threads. Work that occupies both of them would stop the start of the server until it is done.
        /// </summary>
        /// <typeparam name="T">The type of the result.</typeparam>
        private static Task<T> RunOnOwnThread<T>(Func<T> work)
        {
            return Task.Factory.StartNew(
                work,
                CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Creates the nodes of namespace 0 without a server.
        /// </summary>
        /// <param name="telemetry">The telemetry context for the loggers of the nodes.</param>
        /// <returns>The nodes, or <c>null</c> if creating them failed.</returns>
        internal static NodeStateCollection? CreateNodes(ITelemetryContext telemetry)
        {
            try
            {
                return new NodeStateCollection().AddOpcUa(CreateContext(telemetry));
            }
            catch (Exception)
            {
                // the server node manager creates the nodes again and reports the failure as a
                // failure of the server start.
                return null;
            }
        }

        /// <summary>
        /// Creates the context for the nodes.
        /// </summary>
        /// <param name="telemetry">The telemetry context for the loggers of the nodes.</param>
        internal static ISystemContext CreateContext(ITelemetryContext telemetry)
        {
            return new NodeContext(telemetry)
            {
                NamespaceUris = new NamespaceTable(),
                ServerUris = new StringTable()
            };
        }

        /// <summary>
        /// Waits for the nodes and hands them over. The first caller owns them.
        /// </summary>
        /// <param name="ct">Cancels the wait, not the work.</param>
        /// <returns>The nodes, or <c>null</c> if the caller has to create them.</returns>
        public async ValueTask<NodeStateCollection?> TakeAsync(CancellationToken ct)
        {
            Task<NodeStateCollection?>? nodes = Interlocked.Exchange(ref m_nodes, null);
            return nodes == null ? null : await nodes.WaitAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the nodes were handed over or discarded, or never created.
        /// </summary>
        internal bool IsTaken => Volatile.Read(ref m_nodes) == null;

        /// <summary>
        /// Releases nodes that nobody took.
        /// </summary>
        public void Discard()
        {
            Interlocked.Exchange(ref m_nodes, null);
        }

        private static bool LoadEncodeableTypes()
        {
            try
            {
                _ = EncodeableFactory.Create();
                return true;
            }
            catch (Exception)
            {
                // the next caller loads the types again and gets the failure.
                return false;
            }
        }

        /// <summary>
        /// A context that waits for the encodeable types when a node has a structured value. Without
        /// the types such a value would stay undecoded.
        /// </summary>
        private sealed class NodeContext : SystemContext, ISystemContext
        {
            public NodeContext(ITelemetryContext telemetry)
                : base(telemetry)
            {
            }

            /// <inheritdoc/>
            IEncodeableFactory ISystemContext.EncodeableFactory =>
                m_factory ??= Opc.Ua.EncodeableFactory.Create();

            private IEncodeableFactory? m_factory;
        }

        private Task<NodeStateCollection?>? m_nodes;
    }
}
