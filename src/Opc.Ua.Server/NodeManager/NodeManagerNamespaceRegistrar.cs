// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Owns namespace-manager registration for one <see cref="MasterNodeManager"/>: the namespace
    /// admission semaphore, the routing publication whose durable decision is pending, and the
    /// node managers that are being prepared and register namespaces into their staging image.
    /// </summary>
    /// <remarks>
    /// A lifecycle publication enters namespace admission with <see cref="EnterPublicationAsync"/>,
    /// releases it for unrelated aliases while its durable decision runs
    /// (<see cref="ReleaseForDecision"/>, <see cref="ReacquireAfterDecisionAsync"/>) and leaves it with
    /// <see cref="ExitPublication"/>. Registrations that conflict with the pending publication wait until
    /// it is published or abandoned.
    /// </remarks>
    internal sealed class NodeManagerNamespaceRegistrar : IDisposable
    {
        /// <summary>
        /// Creates the registrar over the master's routing table.
        /// </summary>
        /// <param name="server">The hosting server.</param>
        /// <param name="nodeManagers">The routing table owned by the master.</param>
        public NodeManagerNamespaceRegistrar(IServerInternal server, NodeManagerRoutingTable nodeManagers)
        {
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_nodeManagers = nodeManagers ?? throw new ArgumentNullException(nameof(nodeManagers));
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_semaphore.Dispose();
        }

        /// <summary>
        /// Registers a namespace manager, waiting synchronously for a conflicting publication.
        /// </summary>
        /// <param name="namespaceUri">The namespace URI.</param>
        /// <param name="nodeManager">The node manager that owns nodes in the namespace.</param>
        public void RegisterNamespaceManager(string namespaceUri, IAsyncNodeManager nodeManager)
        {
            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }

            if (nodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            IAsyncNodeManager? preparingNodeManager = GetPreparingNodeManager(nodeManager);
            if (TryStage(preparingNodeManager ?? nodeManager, namespaceUri))
            {
                return;
            }

            ThrowIfNamespaceRegistrationFromGetter();
            ChangeNamespaceRegistration(
                namespaceUri, preparingNodeManager ?? nodeManager,
                register: true, visible: preparingNodeManager is null);

            ServerUrisVersion.Update(m_server);
        }

        /// <summary>
        /// Unregisters a namespace manager, waiting synchronously for a conflicting publication.
        /// </summary>
        /// <param name="namespaceUri">The namespace URI.</param>
        /// <param name="nodeManager">The node manager that no longer owns nodes in the namespace.</param>
        /// <returns>Whether the namespace manager was unregistered.</returns>
        public bool UnregisterNamespaceManager(string namespaceUri, IAsyncNodeManager nodeManager)
        {
            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }

            IAsyncNodeManager candidate = nodeManager ?? throw new ArgumentNullException(nameof(nodeManager));
            ChangePreparer.StagingServer? staging =
                ChangePreparer.GetServer(GetPreparingNodeManager(candidate) ?? candidate);
            if (staging is { IsStaging: true })
            {
                return staging.UnstageNamespaceRegistration(namespaceUri);
            }

            ThrowIfNamespaceRegistrationFromGetter();
            return ChangeNamespaceRegistration(namespaceUri, candidate, register: false, visible: true);
        }

        /// <summary>
        /// Registers a namespace manager without blocking the calling thread while a lifecycle publication is active.
        /// </summary>
        /// <param name="namespaceUri">The namespace URI.</param>
        /// <param name="nodeManager">The node manager that owns nodes in the namespace.</param>
        /// <param name="cancellationToken">A token that cancels the wait for namespace registration.</param>
        /// <returns>A task that completes when the namespace manager is registered.</returns>
        public ValueTask RegisterNamespaceManagerAsync(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }

            if (nodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            IAsyncNodeManager? preparingNodeManager = GetPreparingNodeManager(nodeManager);
            if (TryStage(preparingNodeManager ?? nodeManager, namespaceUri))
            {
                return default;
            }

            ThrowIfNamespaceRegistrationFromGetter();
            return RegisterNamespaceManagerCoreAsync(
                namespaceUri,
                preparingNodeManager ?? nodeManager,
                preparingNodeManager is null,
                cancellationToken);
        }

        /// <summary>
        /// Unregisters a namespace manager without blocking the calling thread while a lifecycle publication is
        /// active.
        /// </summary>
        /// <param name="namespaceUri">The namespace URI.</param>
        /// <param name="nodeManager">The node manager that no longer owns nodes in the namespace.</param>
        /// <param name="cancellationToken">A token that cancels the wait for namespace unregistration.</param>
        /// <returns>A task that completes with whether the namespace manager was unregistered.</returns>
        public async ValueTask<bool> UnregisterNamespaceManagerAsync(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }

            if (nodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            ChangePreparer.StagingServer? staging =
                ChangePreparer.GetServer(GetPreparingNodeManager(nodeManager) ?? nodeManager);
            if (staging is { IsStaging: true })
            {
                return staging.UnstageNamespaceRegistration(namespaceUri);
            }

            ThrowIfNamespaceRegistrationFromGetter();
            return await ChangeNamespaceRegistrationAsync(
                namespaceUri, nodeManager, register: false, visible: true, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Finds the prepared node manager that shares the generation identity of a candidate.
        /// </summary>
        /// <param name="nodeManager">The candidate node manager.</param>
        /// <returns>The preparing node manager, or <c>null</c>.</returns>
        public IAsyncNodeManager? GetPreparingNodeManager(IAsyncNodeManager nodeManager)
        {
            lock (m_preparingNodeManagersLock)
            {
                IAsyncNodeManager identity = NodeManagerGenerationRegistry.GetGenerationIdentity(nodeManager);
                return m_preparingNodeManagers.FirstOrDefault(candidate =>
                    ReferenceEquals(NodeManagerGenerationRegistry.GetGenerationIdentity(candidate), identity));
            }
        }

        /// <summary>
        /// Marks a node manager as being prepared, so its namespace registrations go to its staging image.
        /// </summary>
        /// <param name="nodeManager">The node manager.</param>
        /// <param name="preparing">Whether the node manager is being prepared.</param>
        public void SetPreparing(IAsyncNodeManager nodeManager, bool preparing)
        {
            lock (m_preparingNodeManagersLock)
            {
                if (preparing)
                {
                    m_preparingNodeManagers.Add(nodeManager);
                }
                else
                {
                    m_preparingNodeManagers.RemoveAll(candidate =>
                        ReferenceEquals(candidate, nodeManager));
                }
            }
        }

        /// <summary>
        /// Enters namespace admission for a lifecycle publication.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when admission is held.</returns>
        public Task EnterPublicationAsync(CancellationToken cancellationToken)
        {
            return m_semaphore.WaitAsync(cancellationToken);
        }

        /// <summary>
        /// Records the publication that holds namespace admission, so a namespace getter called from route
        /// preparation cannot change serving routes.
        /// </summary>
        /// <param name="owner">The publication.s decision window.</param>
        public void SetPublicationOwner(LifecycleWriter.Mutation.DecisionWindow owner)
        {
            Volatile.Write(ref m_publicationOwner, owner);
        }

        /// <summary>
        /// Creates the reservation that accepts unrelated aliases while the publication's decision is pending.
        /// </summary>
        /// <param name="routes">The reserved route image.</param>
        /// <param name="namespaces">The reserved namespace table publication.</param>
        /// <param name="reservedUris">The unpublished namespace URIs.</param>
        /// <returns>The reservation.</returns>
        public static NamespacePublication CreatePublication(
            NodeManagerRoutingTable.PreparedRoutes routes,
            StringTable.Publication namespaces,
            IEnumerable<string> reservedUris)
        {
            return new NamespacePublication(routes, namespaces, reservedUris);
        }

        /// <summary>
        /// Releases namespace admission while the publication's durable decision runs; unrelated aliases apply
        /// to the reservation meanwhile.
        /// </summary>
        /// <param name="reservation">The publication's reservation.</param>
        public void ReleaseForDecision(NamespacePublication reservation)
        {
            m_publication = reservation;
            m_semaphore.Release();
        }

        /// <summary>
        /// Reacquires namespace admission after the durable decision, before publication or abandonment.
        /// </summary>
        /// <returns>A task that completes when admission is held again.</returns>
        public Task ReacquireAfterDecisionAsync()
        {
            // A completed durable decision cannot be cancelled while excluding an in-flight permitted alias.
            return m_semaphore.WaitAsync(CancellationToken.None);
        }

        /// <summary>
        /// Leaves namespace admission after publication or abandonment and releases the waiting registrations.
        /// </summary>
        /// <param name="reservation">The publication's reservation, if it was created.</param>
        public void ExitPublication(NamespacePublication? reservation)
        {
            Volatile.Write(ref m_publicationOwner, null);
            if (ReferenceEquals(m_publication, reservation))
            {
                m_publication = null;
            }
            reservation?.ReleaseWaiters();
            m_semaphore.Release();
        }

        /// <summary>
        /// Stages a registration into a preparing node manager's private image.
        /// </summary>
        private static bool TryStage(IAsyncNodeManager nodeManager, string namespaceUri)
        {
            ChangePreparer.StagingServer? staging = ChangePreparer.GetServer(nodeManager);
            if (staging is { IsStaging: true })
            {
                staging.NamespaceUris.GetIndexOrAppend(namespaceUri);
                staging.StageNamespaceRegistration(namespaceUri);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Applies a serving alias registration through the shared namespace reservation merge.
        /// </summary>
        private async ValueTask RegisterNamespaceManagerCoreAsync(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            bool visible,
            CancellationToken cancellationToken)
        {
            await ChangeNamespaceRegistrationAsync(
                namespaceUri, nodeManager, register: true, visible, cancellationToken).ConfigureAwait(false);

            // the namespace is registered: no longer cancelled.
            await ServerUrisVersion.UpdateAsync(m_server, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Applies unrelated aliases to both reserved images and waits only for conflicting namespace changes.
        /// </summary>
        private bool ChangeNamespaceRegistration(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            bool register,
            bool visible)
        {
            while (true)
            {
                SemaphoreSlim released;
                NamespacePublication waiting;
                m_semaphore.Wait();
                try
                {
                    if (TryChangeNamespaceRegistration(
                        namespaceUri, nodeManager, register, visible, out bool changed,
                        out NamespacePublication? publication))
                    {
                        return changed;
                    }
                    waiting = publication;
                    released = waiting.AddWaiter();
                }
                finally
                {
                    m_semaphore.Release();
                }
                using (released)
                {
                    try
                    {
                        released.Wait();
                    }
                    finally
                    {
                        m_semaphore.Wait();
                        try
                        {
                            waiting.RemoveWaiter(released);
                        }
                        finally
                        {
                            m_semaphore.Release();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Applies namespace changes asynchronously, without borrowing a thread for a conflicting decision wait.
        /// </summary>
        private async ValueTask<bool> ChangeNamespaceRegistrationAsync(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            bool register,
            bool visible,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                Task released;
                await m_semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (TryChangeNamespaceRegistration(
                        namespaceUri, nodeManager, register, visible, out bool changed,
                        out NamespacePublication? publication))
                    {
                        return changed;
                    }
                    released = publication.WhenReleased;
                }
                finally
                {
                    m_semaphore.Release();
                }
                await released.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Attempts one namespace mutation or identifies the exact publication whose release makes it admissible.
        /// </summary>
        private bool TryChangeNamespaceRegistration(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            bool register,
            bool visible,
            out bool changed,
            [NotNullWhen(false)] out NamespacePublication? blockingPublication)
        {
            NamespacePublication? publication = m_publication;
            int namespaceIndex = m_server.NamespaceUris.GetIndex(namespaceUri);
            if (publication is not null &&
                (publication.ReservedUris.Contains(namespaceUri) ||
                    publication.Routes.ConflictsWithNamespace(namespaceIndex, nodeManager)))
            {
                changed = false;
                blockingPublication = publication;
                return false;
            }
            blockingPublication = null;
            if (register && namespaceIndex < 0)
            {
                namespaceIndex = publication is not null
                    ? publication.Namespaces.GetIndexOrAppend(namespaceUri)
                    : m_server.NamespaceUris.GetIndexOrAppend(namespaceUri);
            }
            if (namespaceIndex < 0)
            {
                changed = false;
            }
            else if (publication is not null)
            {
                changed = publication.Routes.ChangeNamespace(namespaceIndex, nodeManager, register, visible);
            }
            else if (register)
            {
                m_nodeManagers.RegisterNamespace(namespaceIndex, nodeManager, visible);
                changed = true;
            }
            else
            {
                changed = m_nodeManagers.UnregisterNamespace(namespaceIndex, nodeManager);
            }
            return true;
        }

        /// <summary>
        /// Rejects serving namespace mutation from a legacy namespace getter.
        /// </summary>
        private void ThrowIfNamespaceRegistrationFromGetter()
        {
            if (Volatile.Read(ref m_publicationOwner)?.IsRoutePreparationThread == true)
            {
                throw new InvalidOperationException(
                    "Namespace registration cannot change serving routes from a lifecycle publication callback.");
            }
        }

        /// <summary>
        /// Keeps namespace admission and its synchronous waiters attached to one exact routing publication.
        /// </summary>
        internal sealed class NamespacePublication
        {
            /// <summary>
            /// Captures the reserved route image, string-table owner and unpublished namespace suffix.
            /// </summary>
            public NamespacePublication(
                NodeManagerRoutingTable.PreparedRoutes routes,
                StringTable.Publication namespaces,
                IEnumerable<string> reservedUris)
            {
                Routes = routes;
                Namespaces = namespaces;
                ReservedUris = new HashSet<string>(reservedUris, StringComparer.Ordinal);
            }

            /// <summary>
            /// Gets the exact routing reservation that accepts permitted alias mutations.
            /// </summary>
            public NodeManagerRoutingTable.PreparedRoutes Routes { get; }

            /// <summary>
            /// Gets the exact namespace reservation that preserves staged namespace indices.
            /// </summary>
            public StringTable.Publication Namespaces { get; }

            /// <summary>
            /// Gets the unpublished URI suffix whose registration must await the decision.
            /// </summary>
            public HashSet<string> ReservedUris { get; }

            /// <summary>
            /// Gets completion after all reservations belonging to the decision have been released.
            /// </summary>
            public Task WhenReleased => m_released.Task;

            /// <summary>
            /// Creates a synchronous compatibility waiter owned and disposed by its registration call.
            /// </summary>
            public SemaphoreSlim AddWaiter()
            {
                var waiter = new SemaphoreSlim(0, 1);
                m_waiters.Add(waiter);
                return waiter;
            }

            /// <summary>
            /// Removes a completed or interrupted compatibility waiter before its caller disposes it.
            /// </summary>
            public void RemoveWaiter(SemaphoreSlim waiter)
            {
                m_waiters.Remove(waiter);
            }

            /// <summary>
            /// Releases conflicting registration calls after publication or abandonment has released all reservations.
            /// </summary>
            public void ReleaseWaiters()
            {
                foreach (SemaphoreSlim waiter in m_waiters)
                {
                    waiter.Release();
                }
                m_waiters.Clear();
                m_released.TrySetResult(true);
            }

            /// <summary>Waiters accessed only within the host's short namespace mutation admission.</summary>
            private readonly List<SemaphoreSlim> m_waiters = [];

            /// <summary>Completion for cancellable asynchronous namespace admission.</summary>
            private readonly TaskCompletionSource<bool> m_released =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly IServerInternal m_server;
        private readonly NodeManagerRoutingTable m_nodeManagers;
        private readonly SemaphoreSlim m_semaphore = new(1, 1);
        private readonly List<IAsyncNodeManager> m_preparingNodeManagers = [];
        private readonly Lock m_preparingNodeManagersLock = new();

        /// <summary>The exact reservation accepting unrelated aliases while its durable decision is pending.</summary>
        private NamespacePublication? m_publication;

        /// <summary>The publication owning namespace admission, including before the decision starts.</summary>
        private LifecycleWriter.Mutation.DecisionWindow? m_publicationOwner;
    }
}
