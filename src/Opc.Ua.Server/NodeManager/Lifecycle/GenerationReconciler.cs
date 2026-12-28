// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Reconciles a published NodeManager generation with the server's active sessions and all-events items.
    /// </summary>
    internal sealed partial class GenerationReconciler
    {
        /// <summary>
        /// Creates a reconciler for one running server instance.
        /// </summary>
        /// <param name="server">The server whose live bindings are reconciled.</param>
        internal GenerationReconciler(IServerInternal server)
        {
            m_server = server ?? throw new ArgumentNullException(nameof(server));
        }

        /// <summary>
        /// Binds a committed generation to the sessions activated concurrently with its commit and to the
        /// all-events monitored items.
        /// Successful records remain authoritative if a later binding fails, allowing recovery without replay.
        /// </summary>
        /// <remarks>
        /// Idle sessions are not replayed into a new generation. A session binds to a generation when it is
        /// activated or re-activated while the generation is live, or while the commit that publishes it is in
        /// progress (<see cref="ObserveActivations"/>). The generation's binding records are the only sessions
        /// that its reconciliation and retirement visit, so publication costs the same however many sessions are
        /// open, and a manager receives <see cref="IAsyncNodeManager.SessionClosingAsync"/> at retirement exactly
        /// for the sessions it received <see cref="IAsyncNodeManager.SessionActivatedAsync"/> for. Closing a
        /// session still notifies every live manager.
        /// </remarks>
        /// <param name="generation">The generation to bind.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="activatedSessions">
        /// The sessions whose activation overlapped the commit, from <see cref="ActivationObserver.Sessions"/>.
        /// </param>
        /// <returns>The bindings successfully established for this generation.</returns>
        internal async ValueTask<Bindings> BindAsync(
            NodeManagerGeneration generation,
            CancellationToken cancellationToken,
            IReadOnlyList<ISession>? activatedSessions = null)
        {
            var bindings = new Bindings();
            if (activatedSessions is { Count: > 0 })
            {
                ISessionManager sessions = m_server.SessionManager;
                foreach (ISession session in activatedSessions)
                {
                    if (generation.Gate.State != NodeManagerGenerationState.Live)
                    {
                        break;
                    }
                    if (!session.Activated ||
                        SessionTermination.IsClosingOrClaimed(session) ||
                        !SessionManager.ContainsRegisteredSession(sessions, session))
                    {
                        continue;
                    }

                    SessionBinding? binding = await ActivateSessionAsync(
                        generation, session, cancellationToken, bindOnly: true).ConfigureAwait(false);
                    if (binding is not null)
                    {
                        bindings.Sessions[session.Id] = binding;
                    }
                }
            }

            foreach (IEventMonitoredItem monitoredItem in m_server.EventManager.GetMonitoredItems())
            {
                if (generation.Gate.State != NodeManagerGenerationState.Live)
                {
                    break;
                }
                if (!monitoredItem.MonitoringAllEvents)
                {
                    continue;
                }

                if (await SubscribeToAllEventsAsync(
                    generation, monitoredItem, cancellationToken).ConfigureAwait(false))
                {
                    bindings.EventMonitoredItems[monitoredItem.Id] = monitoredItem;
                }
            }
            return bindings;
        }

        /// <summary>
        /// Reconciles bindings after publication: the generation's session records against the server's session
        /// registry, and its all-events records against the current item set.
        /// </summary>
        /// <remarks>
        /// Only sessions that hold a binding record are visited, so reconciliation does not grow with idle
        /// sessions. A recorded session that is no longer activated or registered is closed; one that still is gets
        /// its identity refreshed when it changed.
        /// </remarks>
        /// <param name="generation">The generation to reconcile.</param>
        /// <param name="bindings">The bindings established before publication.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when the current binding set has been reconciled.</returns>
        internal async ValueTask ReconcileAsync(
            NodeManagerGeneration generation,
            Bindings bindings,
            CancellationToken cancellationToken)
        {
            if (generation.Gate.State != NodeManagerGenerationState.Live)
            {
                return;
            }
            IAsyncNodeManager nodeManager = generation.NodeManager;
            if (!generation.SessionBindings.IsEmpty)
            {
                ISessionManager sessions = m_server.SessionManager;
                Dictionary<NodeId, ISession>? customSessions = null;
                foreach (KeyValuePair<NodeId, GenerationSessionBindingRecord> binding in
                    generation.SessionBindings.ToArray())
                {
                    if (generation.Gate.State != NodeManagerGenerationState.Live)
                    {
                        return;
                    }
                    // A record without a binding is still activating, and that activation validates the session
                    // itself after its callback returns, unless its callback failed: the failed session is
                    // retried here, so a replacement whose activation failed is not left unbound.
                    if ((binding.Value.Binding?.Session ?? binding.Value.FailedSession) is not { } recorded)
                    {
                        continue;
                    }
                    ISession? current = FindCurrentSession(sessions, recorded, binding.Key, ref customSessions);
                    if (current is not null)
                    {
                        SessionBinding? refreshed = await ActivateSessionAsync(
                            generation, current, cancellationToken, bindOnly: true).ConfigureAwait(false);
                        if (refreshed is not null)
                        {
                            bindings.Sessions[binding.Key] = refreshed;
                            continue;
                        }
                    }

                    await CloseSessionAsync(generation, binding.Key, cancellationToken).ConfigureAwait(false);
                    bindings.Sessions.Remove(binding.Key);
                }
            }

            IList<IEventMonitoredItem> currentItems = m_server.EventManager.GetMonitoredItems();
            var currentItemsById = currentItems.ToDictionary(item => item.Id);
            foreach (KeyValuePair<IEventMonitoredItem, GenerationEventBindingRecord> binding in
                generation.EventBindings.ToArray())
            {
                if (currentItemsById.TryGetValue(binding.Key.Id, out IEventMonitoredItem? currentItem) &&
                    ReferenceEquals(currentItem, binding.Key) &&
                    currentItem.MonitoringAllEvents)
                {
                    continue;
                }

                await ChangeAllEventsSubscriptionAsync(
                    generation,
                    binding.Key,
                    (unsubscribe, eventBinding, ct) => InvokeAllEventsAsync(
                        nodeManager, binding.Key, unsubscribe, eventBinding, ct),
                    unsubscribe: true,
                    cancellationToken).ConfigureAwait(false);
                bindings.EventMonitoredItems.Remove(binding.Key.Id);
            }

            foreach (IEventMonitoredItem monitoredItem in currentItems)
            {
                if (generation.Gate.State != NodeManagerGenerationState.Live)
                {
                    return;
                }
                if (!monitoredItem.MonitoringAllEvents)
                {
                    continue;
                }

                if (await SubscribeToAllEventsAsync(
                    generation, monitoredItem, cancellationToken).ConfigureAwait(false))
                {
                    bindings.EventMonitoredItems[monitoredItem.Id] = monitoredItem;
                }
            }
        }

        /// <summary>
        /// Removes a retired generation's bindings. All-events releases go through the generation's
        /// binding records, so a failed release is retained and retried exactly, even after the
        /// monitored item was deleted from the server.
        /// </summary>
        /// <param name="generation">The retired generation to unbind.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="unsubscribeAllEvents">Whether to remove all-events subscriptions.</param>
        /// <returns>A task that completes when the bindings have been removed.</returns>
        /// <exception cref="ServiceResultException">A manager rejected an all-events release.</exception>
        internal async ValueTask UnbindRetiredAsync(
            NodeManagerGeneration generation,
            bool unsubscribeAllEvents,
            CancellationToken cancellationToken)
        {
            if (unsubscribeAllEvents)
            {
                await ReleaseRetiredEventsAsync(generation, cancellationToken).ConfigureAwait(false);
            }

            await CloseRetiredSessionsAsync(generation, cancellationToken).ConfigureAwait(false);
            if (GetUnroutedBindingOwner(generation) is { } source)
            {
                await CloseRetiredSessionsAsync(source, cancellationToken).ConfigureAwait(false);
            }
        }

        private static async ValueTask CloseRetiredSessionsAsync(
            NodeManagerGeneration generation,
            CancellationToken cancellationToken)
        {
            foreach (NodeId sessionId in generation.SessionBindings.Keys)
            {
                await CloseSessionAsync(generation, sessionId, cancellationToken).ConfigureAwait(false);
            }
        }

        private static NodeManagerGeneration? GetUnroutedBindingOwner(NodeManagerGeneration generation)
        {
            IAsyncNodeManager source = NodeManagerGenerationRegistry.GetIdentity(generation.NodeManager);
            // An independently routed source owns its own retirement, even if it is already retiring.
            return generation.Registry is { } registry &&
                registry.TryGet(source, out NodeManagerGeneration? owner) &&
                owner is not null &&
                !ReferenceEquals(owner, generation) &&
                generation.ResourceOwnership.OwnsUnroutedBindings(generation, owner)
                    ? owner
                    : null;
        }

        /// <summary>
        /// Seals a retired generation's all-events bindings and releases every recorded binding exactly once.
        /// Every all-events binding of a published generation is created through its record, so an item created
        /// against a replacement is never released on the retired generation. Later calls retry only releases
        /// that failed and were retained.
        /// </summary>
        /// <param name="generation">The retired generation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when the bindings were released.</returns>
        /// <exception cref="ServiceResultException">A manager rejected an all-events release.</exception>
        internal async ValueTask ReleaseRetiredEventsAsync(
            NodeManagerGeneration generation,
            CancellationToken cancellationToken)
        {
            generation.TrySealEventBindings();
            await ReleaseOwnedEventsAsync(generation, cancellationToken).ConfigureAwait(false);
            if (GetUnroutedBindingOwner(generation) is { } source)
            {
                await ReleaseOwnedEventsAsync(source, cancellationToken).ConfigureAwait(false);
            }
        }

        private async ValueTask ReleaseOwnedEventsAsync(
            NodeManagerGeneration generation,
            CancellationToken cancellationToken)
        {
            IAsyncNodeManager nodeManager = generation.NodeManager;
            List<Exception>? failures = null;
            foreach (KeyValuePair<IEventMonitoredItem, GenerationEventBindingRecord> binding in
                generation.EventBindings.ToArray())
            {
                IEventMonitoredItem target = binding.Key;
                try
                {
                    ServiceResult result = await ChangeAllEventsSubscriptionAsync(
                        generation,
                        target,
                        (unsubscribe, eventBinding, ct) => InvokeAllEventsAsync(nodeManager, target, unsubscribe, eventBinding, ct),
                        unsubscribe: true,
                        cancellationToken).ConfigureAwait(false);
                    if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadNotSupported)
                    {
                        throw new ServiceResultException(result);
                    }
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    (failures ??= []).Add(failure);
                }
            }
            if (failures is not null)
            {
                if (failures.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }
                throw new AggregateException(
                    "Retired NodeManager all-events bindings could not be released.", failures);
            }
        }

        /// <summary>
        /// Removes exactly the bindings owned by a partially prepared generation.
        /// </summary>
        /// <param name="generation">The generation to unbind.</param>
        /// <param name="bindings">The captured bindings to remove.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when the captured bindings have been removed.</returns>
        internal async ValueTask UnbindAsync(
            NodeManagerGeneration generation,
            Bindings bindings,
            CancellationToken cancellationToken)
        {
            IAsyncNodeManager nodeManager = generation.NodeManager;
            foreach (IEventMonitoredItem monitoredItem in bindings.EventMonitoredItems.Values)
            {
                ServiceResult result = await ChangeAllEventsSubscriptionAsync(
                    generation,
                    monitoredItem,
                    (unsubscribe, eventBinding, ct) => InvokeAllEventsAsync(nodeManager, monitoredItem, unsubscribe, eventBinding, ct),
                    unsubscribe: true,
                    cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadNotSupported)
                {
                    throw new ServiceResultException(result);
                }
            }

            foreach (KeyValuePair<NodeId, SessionBinding> binding in bindings.Sessions)
            {
                if (binding.Value.Generation.TryGetGeneration(out NodeManagerGeneration? boundGeneration))
                {
                    await CloseSessionAsync(boundGeneration!, binding.Key, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    using var sessionContext = new OperationContext(binding.Value.Session, DiagnosticsMasks.None);
                    await nodeManager.SessionClosingAsync(
                        sessionContext, binding.Key, deleteSubscriptions: false, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Binds a session to a generation, calling the manager's activation callback unless the generation is
        /// already bound to the session with its current identity.
        /// </summary>
        /// <param name="generation">The generation to bind.</param>
        /// <param name="session">The session to bind.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="unchangedIdentity">
        /// Whether this is the notification of an activation that kept the session's identity: a binding with an
        /// equivalent identity is refreshed to the current identity object without a callback.
        /// </param>
        /// <param name="bindOnly">
        /// Whether the caller only establishes bindings (publication and reconciliation) and delivers no activation:
        /// a binding with an equivalent identity is kept as it is without a callback, so the pending notification of
        /// that activation still decides whether a callback is due.
        /// </param>
        /// <returns>The binding, or <c>null</c> when the session could not be bound.</returns>
        internal async ValueTask<SessionBinding?> ActivateSessionAsync(
            NodeManagerGeneration generation,
            ISession session,
            CancellationToken cancellationToken,
            bool unchangedIdentity = false,
            bool bindOnly = false)
        {
            while (true)
            {
                GenerationSessionBindingRecord bindingRecord = generation.SessionBindings.GetOrAdd(
                    session.Id,
                    static _ => new GenerationSessionBindingRecord());
                await bindingRecord.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!generation.SessionBindings.TryGetValue(session.Id, out GenerationSessionBindingRecord? current) ||
                    !ReferenceEquals(current, bindingRecord))
                {
                    bindingRecord.Semaphore.Release();
                    continue;
                }

                try
                {
                    if (bindingRecord.Binding is { } existing &&
                        ReferenceEquals(existing.Session, session))
                    {
                        // Read the identity once: a concurrent activation may install another one, and the binding
                        // must record the identity that was compared, so that activation's notification still sees
                        // a change.
                        IUserIdentity currentIdentity = session.EffectiveIdentity;
                        if (ReferenceEquals(existing.Identity, currentIdentity))
                        {
                            return existing;
                        }
                        if (bindOnly && existing.Identity.Equals(currentIdentity))
                        {
                            // An equivalent reactivation may have installed a new identity object whose notification
                            // has not run yet. Binding alone does not deliver it: keep the snapshot, so that
                            // notification refreshes it without a callback, or delivers a change it carries.
                            return existing;
                        }
                        if (unchangedIdentity && existing.Identity.Equals(currentIdentity))
                        {
                            // A reactivation that kept the identity may still install a new identity object. Only a
                            // generation that has not bound this session yet needs the callback; refresh the
                            // snapshot so a later reconciliation does not treat the new object as an identity change.
                            // The bound identity itself must be equivalent: a notification of an earlier identity
                            // change may still be on its way, and this activation then delivers that change.
                            var refreshedBinding = new SessionBinding(session, currentIdentity, existing.Generation);
                            bindingRecord.Binding = refreshedBinding;
                            return refreshedBinding;
                        }
                    }

                    if (bindingRecord.Binding is { } previous &&
                        !ReferenceEquals(previous.Session, session))
                    {
                        using var previousContext = new OperationContext(previous.Session, DiagnosticsMasks.None);
                        await generation.NodeManager.SessionClosingAsync(
                            previousContext,
                            session.Id,
                            deleteSubscriptions: false,
                            cancellationToken).ConfigureAwait(false);
                    }

                    bindingRecord.Binding = null;
                    SessionBinding? binding;
                    try
                    {
                        binding = await ActivateSessionCallbackAsync(
                            generation, session, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // The callback compensated its own activation; keep the session so reconciliation retries it.
                        bindingRecord.FailedSession = session;
                        throw;
                    }
                    bindingRecord.FailedSession = null;
                    bindingRecord.Binding = binding;
                    if (binding is null)
                    {
                        RemoveSessionBindingRecord(generation, session.Id, bindingRecord);
                    }
                    return binding;
                }
                finally
                {
                    bindingRecord.Semaphore.Release();
                }
            }
        }

        /// <summary>
        /// Resolves the activated, registered session that a binding record still stands for.
        /// </summary>
        /// <param name="sessions">The server's session manager.</param>
        /// <param name="recorded">The session object the record was bound with.</param>
        /// <param name="sessionId">The record's session identifier.</param>
        /// <param name="customSessions">
        /// The current sessions of a custom manager, listed once on first use and shared across records.
        /// </param>
        /// <returns>The session to keep bound, or <c>null</c> when the record must be closed.</returns>
        private static ISession? FindCurrentSession(
            ISessionManager sessions,
            ISession recorded,
            NodeId sessionId,
            ref Dictionary<NodeId, ISession>? customSessions)
        {
            if (SessionManager.TryGetRegistration(sessions, recorded, out bool registered))
            {
                return registered && recorded.Activated && !SessionTermination.IsClosingOrClaimed(recorded)
                    ? recorded
                    : null;
            }

            // A session manager view that is not a SessionManager answers through its session list, and may list
            // another session object under the same identifier.
            if (customSessions is null)
            {
                customSessions = [];
                foreach (ISession session in sessions.GetSessions())
                {
                    if (session.Activated && !SessionTermination.IsClosingOrClaimed(session))
                    {
                        customSessions[session.Id] = session;
                    }
                }
            }
            return customSessions.TryGetValue(sessionId, out ISession? current) ? current : null;
        }

        internal static async ValueTask<bool> CloseSessionAsync(
            NodeManagerGeneration generation,
            NodeId sessionId,
            CancellationToken cancellationToken,
            bool deleteSubscriptions = false,
            Func<OperationContext, CancellationToken, ValueTask>? dispatchAsync = null)
        {
            if (!generation.SessionBindings.TryGetValue(sessionId, out GenerationSessionBindingRecord? bindingRecord))
            {
                return false;
            }

            await bindingRecord.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (bindingRecord.Binding is not { } binding)
                {
                    RemoveSessionBindingRecord(generation, sessionId, bindingRecord);
                    return false;
                }

                using var sessionContext = new OperationContext(binding.Session, DiagnosticsMasks.None);
                if (dispatchAsync is null)
                {
                    await generation.NodeManager.SessionClosingAsync(
                        sessionContext,
                        sessionId,
                        deleteSubscriptions,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await dispatchAsync(sessionContext, cancellationToken).ConfigureAwait(false);
                }
                bindingRecord.Binding = null;
                RemoveSessionBindingRecord(generation, sessionId, bindingRecord);
                return true;
            }
            finally
            {
                bindingRecord.Semaphore.Release();
            }
        }

        private static void RemoveSessionBindingRecord(
            NodeManagerGeneration generation,
            NodeId sessionId,
            GenerationSessionBindingRecord bindingRecord)
        {
            ((ICollection<KeyValuePair<NodeId, GenerationSessionBindingRecord>>)generation.SessionBindings).Remove(
                new KeyValuePair<NodeId, GenerationSessionBindingRecord>(sessionId, bindingRecord));
        }

        private async ValueTask<SessionBinding?> ActivateSessionCallbackAsync(
            NodeManagerGeneration generation,
            ISession session,
            CancellationToken cancellationToken)
        {
            IAsyncNodeManager nodeManager = generation.NodeManager;
            while (true)
            {
                using var context = new OperationContext(session, DiagnosticsMasks.None);
                IUserIdentity identity = context.UserIdentity;
                try
                {
                    await nodeManager.SessionActivatedAsync(context, session.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    try
                    {
                        await nodeManager.SessionClosingAsync(
                            context, session.Id, deleteSubscriptions: false, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                    {
                        throw new AggregateException(
                            "NodeManager session activation and cleanup both failed.", failure, cleanupFailure);
                    }
                    throw;
                }

                if (ReferenceEquals(identity, session.EffectiveIdentity) &&
                    session.Activated &&
                    !SessionTermination.IsClosingOrClaimed(session) &&
                    SessionManager.ContainsRegisteredSession(m_server.SessionManager, session))
                {
                    return new SessionBinding(session, identity, generation.Reference);
                }
                if (!session.Activated ||
                    SessionTermination.IsClosingOrClaimed(session) ||
                    !SessionManager.ContainsRegisteredSession(m_server.SessionManager, session))
                {
                    await nodeManager.SessionClosingAsync(
                        context, session.Id, deleteSubscriptions: false, cancellationToken).ConfigureAwait(false);
                    return null;
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private async ValueTask<bool> SubscribeToAllEventsAsync(
            NodeManagerGeneration generation,
            IEventMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (!m_server.EventManager.Contains(monitoredItem))
            {
                return false;
            }

            IAsyncNodeManager nodeManager = generation.NodeManager;
            ServiceResult result = await ChangeAllEventsSubscriptionAsync(
                generation,
                monitoredItem,
                (unsubscribe, eventBinding, ct) => InvokeAllEventsAsync(
                    nodeManager, monitoredItem, unsubscribe, eventBinding, ct),
                unsubscribe: false,
                cancellationToken,
                refreshExisting: false).ConfigureAwait(false);
            if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadNotSupported)
            {
                throw new ServiceResultException(result);
            }
            return result.StatusCode != StatusCodes.BadNotSupported;
        }

        /// <summary>
        /// Changes one generation's all-events binding without holding synchronization across manager callbacks.
        /// </summary>
        /// <param name="generation">The generation owning the binding.</param>
        /// <param name="monitoredItem">The exact item instance being changed.</param>
        /// <param name="dispatchAsync">The callback that changes the binding; it receives the record's binding.</param>
        /// <param name="unsubscribe">Whether to remove the binding.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <param name="refreshExisting">
        /// Whether an existing binding receives another callback for modification. Reconciliation only ensures
        /// that a binding exists and never replays its initial callback.
        /// </param>
        /// <returns>The manager's subscription result.</returns>
        internal ValueTask<ServiceResult> ChangeAllEventsSubscriptionAsync(
            NodeManagerGeneration generation,
            IEventMonitoredItem monitoredItem,
            Func<bool, AllEventsBinding?, CancellationToken, ValueTask<ServiceResult>> dispatchAsync,
            bool unsubscribe,
            CancellationToken cancellationToken,
            bool refreshExisting = true)
        {
            GenerationEventBindingRecord? record = generation.GetEventBinding(monitoredItem, unsubscribe);
            if (record is null)
            {
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            }
            if (unsubscribe)
            {
                return UnsubscribeAllEventsAsync(
                    generation, monitoredItem, record, dispatchAsync, cancellationToken);
            }

            return SubscribeAllEventsAsync(
                generation, monitoredItem, record, dispatchAsync, refreshExisting, cancellationToken);
        }

        private async ValueTask<ServiceResult> SubscribeAllEventsAsync(
            NodeManagerGeneration generation,
            IEventMonitoredItem monitoredItem,
            GenerationEventBindingRecord record,
            Func<bool, AllEventsBinding?, CancellationToken, ValueTask<ServiceResult>> dispatchAsync,
            bool refreshExisting,
            CancellationToken cancellationToken)
        {
            Task<bool>? pending = null;
            TaskCompletionSource<bool>? owner = null;
            bool rebinding = false;
            lock (record.Sync)
            {
                if (record.State == GenerationEventBindingState.Removed ||
                    record.RemovalRequested ||
                    (!refreshExisting && record.State == GenerationEventBindingState.Bound))
                {
                    return ServiceResult.Good;
                }
                if (record.State is GenerationEventBindingState.Subscribing or
                    GenerationEventBindingState.Unsubscribing)
                {
                    pending = record.Completion!.Task;
                }
                else
                {
                    // Re-subscribing a bound item (for example on Modify) still reaches the manager; a rejection
                    // leaves the existing binding in place.
                    rebinding = record.State == GenerationEventBindingState.Bound;
                    record.State = GenerationEventBindingState.Subscribing;
                    record.Completion = owner = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            if (pending is not null)
            {
                bool bound = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
                return bound && !refreshExisting ? ServiceResult.Good : await SubscribeAllEventsAsync(
                    generation, monitoredItem, record, dispatchAsync, refreshExisting, cancellationToken)
                    .ConfigureAwait(false);
            }

            Exception? failure = null;
            bool threw = false;
            ServiceResult result;
            try
            {
                result = await DispatchAllEventsAsync(record, dispatchAsync, false, cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadNotSupported)
                {
                    failure = new ServiceResultException(result);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = ex;
                threw = true;
                result = ServiceResult.Create(
                    ex, StatusCodes.BadUnexpectedError, "The all-events binding callback failed.");
            }

            // A manager that does not source all events keeps a bound record so that the item's release is still
            // delivered to it exactly once, as for every other attempted owner.
            bool itemRemains = monitoredItem.MonitoringAllEvents &&
                m_server.EventManager.Contains(monitoredItem);
            bool removeAfterBind;
            lock (record.Sync)
            {
                removeAfterBind = record.RemovalRequested || !itemRemains || (failure is not null && !rebinding);
                record.State = removeAfterBind
                    ? GenerationEventBindingState.Unsubscribing
                    : GenerationEventBindingState.Bound;
                if (!removeAfterBind)
                {
                    record.Completion = null;
                    if (failure is null)
                    {
                        record.HasSources = result.StatusCode != StatusCodes.BadNotSupported;
                    }
                }
            }

            if (removeAfterBind)
            {
                try
                {
                    ServiceResult cleanup = await DispatchAllEventsAsync(record, dispatchAsync, true,
                        CancellationToken.None).ConfigureAwait(false);
                    if (ServiceResult.IsBad(cleanup) && cleanup.StatusCode != StatusCodes.BadNotSupported)
                    {
                        throw new ServiceResultException(cleanup);
                    }
                }
                catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                {
                    // The release failed, so the manager may still hold the binding: keep it recorded so a later
                    // release retries it instead of leaking.
                    lock (record.Sync)
                    {
                        record.State = GenerationEventBindingState.Bound;
                        record.RemovalRequested = true;
                        record.Completion = null;
                    }
                    RetainItemForRetry(record, monitoredItem);
                    owner!.TrySetResult(true);
                    if (failure is not null)
                    {
                        throw new AggregateException(
                            "NodeManager event binding and cleanup both failed.", failure, cleanupFailure);
                    }
                    throw;
                }

                MarkRemoved(generation, monitoredItem, record);
                owner!.TrySetResult(false);
                if (failure is not null)
                {
                    throw failure;
                }
                return result;
            }

            owner!.TrySetResult(true);
            if (threw)
            {
                throw failure!;
            }
            return result;
        }

        private async ValueTask<ServiceResult> UnsubscribeAllEventsAsync(
            NodeManagerGeneration generation,
            IEventMonitoredItem monitoredItem,
            GenerationEventBindingRecord record,
            Func<bool, AllEventsBinding?, CancellationToken, ValueTask<ServiceResult>> dispatchAsync,
            CancellationToken cancellationToken)
        {
            Task<bool>? pending = null;
            TaskCompletionSource<bool>? owner = null;
            lock (record.Sync)
            {
                if (record.State == GenerationEventBindingState.Removed)
                {
                    return ServiceResult.Good;
                }
                if (record.State == GenerationEventBindingState.Subscribing)
                {
                    // The in-flight bind observes the request when its callback returns and releases the
                    // binding itself, so the release does not wait for a manager callback it does not own.
                    record.RemovalRequested = true;
                    return ServiceResult.Good;
                }
                if (record.State == GenerationEventBindingState.Unsubscribing)
                {
                    // The active release reports its real outcome.
                    record.RemovalRequested = true;
                    pending = record.Completion!.Task;
                }
                else
                {
                    record.State = GenerationEventBindingState.Unsubscribing;
                    record.RemovalRequested = true;
                    record.Completion = owner = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            if (pending is not null)
            {
                bool stillBound = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
                return stillBound
                    ? await UnsubscribeAllEventsAsync(
                        generation, monitoredItem, record, dispatchAsync, cancellationToken)
                        .ConfigureAwait(false)
                    : ServiceResult.Good;
            }

            try
            {
                ServiceResult result = await DispatchAllEventsAsync(record, dispatchAsync, true, cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadNotSupported)
                {
                    lock (record.Sync)
                    {
                        record.State = GenerationEventBindingState.Bound;
                        record.RemovalRequested = true;
                        record.Completion = null;
                    }
                    RetainItemForRetry(record, monitoredItem);
                    owner!.TrySetResult(true);
                    return result;
                }

                MarkRemoved(generation, monitoredItem, record);
                owner!.TrySetResult(false);
                return result;
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                lock (record.Sync)
                {
                    record.State = GenerationEventBindingState.Bound;
                    record.RemovalRequested = true;
                    record.Completion = null;
                }
                RetainItemForRetry(record, monitoredItem);
                owner!.TrySetResult(true);
                throw;
            }
        }

        private static void RetainItemForRetry(
            GenerationEventBindingRecord record,
            IEventMonitoredItem monitoredItem)
        {
            if (!MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                return;
            }
            lock (record.Sync)
            {
                if (record.State == GenerationEventBindingState.Removed || record.RetainsDisposal)
                {
                    return;
                }
                record.RetainsDisposal = true;
                binding.DeferDisposal();
            }
        }

        /// <summary>
        /// Dispatches one change with the record's binding, which identifies the exact logical owner to the
        /// manager and to every facade that forwards it.
        /// </summary>
        private static async ValueTask<ServiceResult> DispatchAllEventsAsync(
            GenerationEventBindingRecord record,
            Func<bool, AllEventsBinding?, CancellationToken, ValueTask<ServiceResult>> dispatchAsync,
            bool unsubscribe,
            CancellationToken cancellationToken)
        {
            return await dispatchAsync(unsubscribe, record.Binding, cancellationToken).ConfigureAwait(false) ??
                ServiceResult.Good;
        }

        private static void MarkRemoved(
            NodeManagerGeneration generation,
            IEventMonitoredItem monitoredItem,
            GenerationEventBindingRecord record)
        {
            // A sealed generation keeps the removed record so a later release is not dispatched twice.
            if (!generation.EventBindingsSealed)
            {
                ((ICollection<KeyValuePair<IEventMonitoredItem, GenerationEventBindingRecord>>)
                    generation.EventBindings).Remove(
                    new KeyValuePair<IEventMonitoredItem, GenerationEventBindingRecord>(monitoredItem, record));
            }
            bool completeDeferredDisposal;
            lock (record.Sync)
            {
                completeDeferredDisposal = record.RetainsDisposal;
                record.RetainsDisposal = false;
                record.State = GenerationEventBindingState.Removed;
                record.Completion = null;
            }
            if (completeDeferredDisposal &&
                MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                binding.CompleteDeferredDisposal();
            }
        }

        private static async ValueTask<ServiceResult> InvokeAllEventsAsync(
            IAsyncNodeManager nodeManager,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken)
        {
            using var context = new OperationContext(monitoredItem);
            return await EventSubscriptionChange.ChangeAllEventsAsync(
                0,
                nodeManager, context, monitoredItem.SubscriptionId, monitoredItem, unsubscribe, binding,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Holds the session and all-events bindings established for one generation.
        /// </summary>
        internal sealed class Bindings
        {
            /// <summary>
            /// Gets session bindings keyed by the session identity.
            /// </summary>
            internal Dictionary<NodeId, SessionBinding> Sessions { get; } = [];

            /// <summary>
            /// Gets all-events bindings keyed by monitored-item identity.
            /// </summary>
            internal Dictionary<uint, IEventMonitoredItem> EventMonitoredItems { get; } = [];
        }

        internal sealed class SessionBinding
        {
            /// <summary>
            /// Creates a binding record for one activated session.
            /// </summary>
            /// <param name="session">The activated session.</param>
            /// <param name="identity">The identity used during activation.</param>
            /// <param name="generation">The generation receiving the activation callback.</param>
            internal SessionBinding(
                ISession session,
                IUserIdentity identity,
                NodeManagerGenerationReference generation)
            {
                Session = session;
                Identity = identity;
                Generation = generation;
            }

            /// <summary>
            /// Gets the activated session.
            /// </summary>
            internal ISession Session { get; }

            /// <summary>
            /// Gets the identity used during activation.
            /// </summary>
            internal IUserIdentity Identity { get; }

            /// <summary>
            /// Gets the generation identity associated with the binding.
            /// </summary>
            internal NodeManagerGenerationReference Generation { get; }
        }

        /// <summary>
        /// Marks a session activation in progress until the returned scope is disposed. A commit observing
        /// activations binds the session to the generations it publishes, so an activation that took its view of
        /// the managers before the publication still reaches them.
        /// </summary>
        /// <param name="session">The session being activated.</param>
        /// <returns>The scope that ends the activation.</returns>
        internal ActivationScope BeginActivation(ISession session)
        {
            lock (m_activationLock)
            {
                m_activating.TryGetValue(session, out int count);
                m_activating[session] = count + 1;
                foreach (ActivationObserver observer in m_activationObservers)
                {
                    observer.Add(session);
                }
            }
            return new ActivationScope(this, session);
        }

        /// <summary>
        /// Starts recording the sessions whose activation is in progress now or starts before the observer is
        /// disposed. A commit observes from before its publication until its bindings are established.
        /// </summary>
        /// <returns>The observer.</returns>
        internal ActivationObserver ObserveActivations()
        {
            lock (m_activationLock)
            {
                var observer = new ActivationObserver(this, m_activating.Keys);
                m_activationObservers.Add(observer);
                return observer;
            }
        }

        private void EndActivation(ISession session)
        {
            lock (m_activationLock)
            {
                if (m_activating.TryGetValue(session, out int count) && count > 1)
                {
                    m_activating[session] = count - 1;
                }
                else
                {
                    m_activating.Remove(session);
                }
            }
        }

        private void StopObserving(ActivationObserver observer)
        {
            lock (m_activationLock)
            {
                m_activationObservers.Remove(observer);
            }
        }

        /// <summary>
        /// Ends one session activation.
        /// </summary>
        internal readonly struct ActivationScope : IDisposable
        {
            internal ActivationScope(GenerationReconciler owner, ISession session)
            {
                m_owner = owner;
                m_session = session;
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                m_owner?.EndActivation(m_session);
            }

            private readonly GenerationReconciler m_owner;
            private readonly ISession m_session;
        }

        /// <summary>
        /// Records the sessions activated while one commit is in progress.
        /// </summary>
        internal sealed class ActivationObserver : IDisposable
        {
            internal ActivationObserver(GenerationReconciler owner, IEnumerable<ISession> activating)
            {
                m_owner = owner;
                // Sessions are tracked by reference: a replacement session that equals the original must still be
                // recorded, because the registration checks that consume these sessions compare by reference.
                m_sessions = new HashSet<ISession>(activating, SessionReferenceComparer.Instance);
            }

            /// <summary>
            /// Gets the recorded sessions. They remain readable after the observer is disposed, so a retried
            /// binding step binds the same sessions.
            /// </summary>
            internal IReadOnlyList<ISession> Sessions
            {
                get
                {
                    lock (m_owner.m_activationLock)
                    {
                        return [.. m_sessions];
                    }
                }
            }

            /// <summary>
            /// Records a session; the caller holds the owner's activation lock.
            /// </summary>
            internal void Add(ISession session)
            {
                m_sessions.Add(session);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                m_owner.StopObserving(this);
            }

            private readonly GenerationReconciler m_owner;
            private readonly HashSet<ISession> m_sessions;
        }

        /// <summary>
        /// Compares sessions by reference identity, independent of any equality a session type defines.
        /// </summary>
        private sealed class SessionReferenceComparer : IEqualityComparer<ISession>
        {
            /// <summary>
            /// Gets the shared comparer.
            /// </summary>
            internal static SessionReferenceComparer Instance { get; } = new();

            /// <inheritdoc/>
            public bool Equals(ISession? x, ISession? y)
            {
                return ReferenceEquals(x, y);
            }

            /// <inheritdoc/>
            public int GetHashCode(ISession obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        private readonly Lock m_activationLock = new();
        private readonly Dictionary<ISession, int> m_activating = new(SessionReferenceComparer.Instance);
        private readonly List<ActivationObserver> m_activationObservers = [];
        private readonly IServerInternal m_server;
    }
}
