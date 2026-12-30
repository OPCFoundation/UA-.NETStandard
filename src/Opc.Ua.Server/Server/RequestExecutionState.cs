// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The state the server keeps while it executes one <see cref="OperationContext"/>: the routing
    /// view and its pin, the response byte budget, the request-tracking and Session-less leases, the
    /// node-management admission and history flow of callbacks, and the per-request system-context
    /// and namespace default-permission caches.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="OperationContext"/> is the request descriptor node managers and extensions read
    /// (request header data, Session, identity, locales, diagnostics mask, deadline); this struct is
    /// what the server itself needs to run the request. It is a field of the context, reached by
    /// reference through <see cref="OperationContext.Execution"/>, so it adds no allocation to the
    /// per-request hot path. Never copy it: every member must run on the context's own field.
    /// </para>
    /// <para>
    /// The state never holds a reference to its context. Members that bind something to the
    /// context (a system-context copy, a routing cohort, request completion) take it as
    /// <c>owner</c>, which must be the context whose field this is.
    /// </para>
    /// <para>
    /// The fields that a plain service request (Read, Write, Call, Browse on one node manager)
    /// never sets are kept in a <see cref="ColdState"/> created on first use, so the context of a
    /// plain request stays small.
    /// </para>
    /// </remarks>
    internal struct RequestExecutionState
    {
        /// <summary>
        /// Makes this the state of a node-management callback context of <paramref name="request"/>:
        /// it shares the request's routing view, string table and admission, and gets its own permit.
        /// </summary>
        /// <param name="request">The request context the callback runs for.</param>
        /// <param name="callbackPermit">The callback's own permit.</param>
        internal void InitializeCallback(OperationContext request, NodeManagerCallbackPermit? callbackPermit)
        {
            ref RequestExecutionState requestState = ref request.Execution;
            Readiness = requestState.Readiness;
            PublicationDecision = requestState.PublicationDecision;
            NodeManagerCallbackPermit = callbackPermit;
            HistoryFlow = requestState.HistoryFlow;
            m_callbackRequest = Volatile.Read(ref requestState.m_callbackRequest) ?? request;
        }

        /// <summary>
        /// Makes this callback state charge the response byte budget of <paramref name="request"/>.
        /// </summary>
        /// <param name="request">The request context whose budget is charged.</param>
        internal void ShareResponseBudget(OperationContext request)
        {
            Cold.ResponseBudgetOwner = request.Execution.m_cold?.ResponseBudgetOwner ?? request;
        }

        /// <summary>
        /// Sets the construction-bound checkpoint observed before a null-cohort routing bootstrap
        /// reads its pin state.
        /// </summary>
        /// <param name="beforeRoutingBootstrap">The checkpoint.</param>
        internal void SetRoutingBootstrapCheckpoint(Action beforeRoutingBootstrap)
        {
            Cold.BeforeRoutingBootstrap =
                beforeRoutingBootstrap ?? throw new ArgumentNullException(nameof(beforeRoutingBootstrap));
        }

        /// <summary>
        /// Gets the routing view explicitly owned by this operation, if it is dispatching a service.
        /// Internal subscriber contexts without a service scope use live routing.
        /// </summary>
        internal NodeManagerRoutingTable.RoutingSnapshot? RoutingSnapshot
        {
            get => Volatile.Read(ref m_callbackRequest)?.Execution.RoutingSnapshot ?? m_routingSnapshot;
            private set => m_routingSnapshot = value;
        }

        /// <summary>
        /// Gets or sets the local initializer that admitted this request, independently of its routing view.
        /// </summary>
        internal NodeManagerReadinessScope? Readiness
        {
            get => Volatile.Read(ref m_cold)?.Readiness;
            set
            {
                if (value is not null || Volatile.Read(ref m_cold) is not null)
                {
                    Cold.Readiness = value;
                }
            }
        }

        /// <summary>
        /// Identifies a local durable decision when its callback invokes node management.
        /// </summary>
        internal NodeManagerDecisionContext? PublicationDecision
        {
            get => Volatile.Read(ref m_cold)?.PublicationDecision;
            set
            {
                if (value is not null || Volatile.Read(ref m_cold) is not null)
                {
                    Cold.PublicationDecision = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the revocable permit for a node-management callback.
        /// </summary>
        internal NodeManagerCallbackPermit? NodeManagerCallbackPermit
        {
            get => Volatile.Read(ref m_cold)?.NodeManagerCallbackPermit;
            set
            {
                if (value is not null || Volatile.Read(ref m_cold) is not null)
                {
                    Cold.NodeManagerCallbackPermit = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the HistoryRead request, manager callback and resumed read that history continuation
        /// calls made through this context belong to. The dispatcher sets it around each manager callback.
        /// </summary>
        internal SessionContinuationPoints.HistoryFlow HistoryFlow
        {
            get => Volatile.Read(ref m_cold) is { } cold ? cold.HistoryFlow : default;
            set => Cold.HistoryFlow = value;
        }

        /// <summary>
        /// Gets whether this operation currently owns a routing-view pin.
        /// </summary>
        internal bool HasRoutingPin =>
            Volatile.Read(ref m_callbackRequest)?.Execution.HasRoutingPin ??
            (Volatile.Read(ref m_routingPinState) is
                kRoutingPinActive or kRoutingPinTemporary or kRoutingPinDisposedActive or kRoutingPinCohortOwned);

        /// <summary>
        /// Gets whether this operation's pin protects the currently selected routing view.
        /// </summary>
        internal bool RoutingPinMatchesSnapshot =>
            Volatile.Read(ref m_callbackRequest)?.Execution.RoutingPinMatchesSnapshot ??
            (m_routingSnapshot is { } snapshot &&
             HasRoutingPin &&
             ReferenceEquals(Volatile.Read(ref m_routingEpoch), snapshot.Epoch));

        /// <summary>
        /// The id of the Session an ActivateSession request is activating, or null.
        /// </summary>
        /// <remarks>
        /// An ActivateSession request runs without a Session context (its Session is not
        /// activated yet, so <see cref="OperationContext.Session"/> and
        /// <see cref="OperationContext.SessionId"/> stay null), but a close of the Session it
        /// targets still has to abort it like any other outstanding request of that Session
        /// (OPC 10000-4 5.7.2.1). It is assigned before the request is registered with the
        /// request manager and never changes afterwards.
        /// </remarks>
        internal NodeId ActivationTargetSessionId
        {
            get => Volatile.Read(ref m_cold)?.ActivationTargetSessionId ?? default;
            set => Cold.ActivationTargetSessionId = value;
        }

        /// <summary>
        /// Whether a CreateSession request's client certificate is kept although an
        /// <see cref="StandardServer.OnApplicationCertificateError"/> override accepted a
        /// validation error for it.
        /// </summary>
        /// <remarks>
        /// Assigned before the session manager creates the Session, so the Session is
        /// marked as not validated (<see cref="ClientCertificateProvenance"/>) before it is
        /// published to other requests, to role evaluation or to a session mirror.
        /// </remarks>
        internal bool ClientCertificateErrorAccepted
        {
            get => Volatile.Read(ref m_cold)?.ClientCertificateErrorAccepted == true;
            set => Cold.ClientCertificateErrorAccepted = value;
        }

        /// <summary>
        /// The work the TranslateBrowsePathsToNodeIds request may still cost, or null for any other
        /// operation. The dispatcher sets it before it calls a node manager.
        /// </summary>
        internal TranslateBrowsePathBudget? TranslateBudget
        {
            get => Volatile.Read(ref m_cold)?.TranslateBudget;
            set => Cold.TranslateBudget = value;
        }

        /// <summary>
        /// Returns the diagnostic strings of the response, creating them on first use: most
        /// requests write none. A callback context shares the request's table.
        /// </summary>
        internal StringTable GetStringTable()
        {
            if (Volatile.Read(ref m_callbackRequest) is { } request)
            {
                return request.Execution.GetStringTable();
            }
            ColdState cold = Cold;
            StringTable? table = Volatile.Read(ref cold.StringTable);
            if (table != null)
            {
                return table;
            }

            table = new StringTable();
            return Interlocked.CompareExchange(ref cold.StringTable, table, null) ?? table;
        }

        /// <summary>
        /// The string table if anything asked for it, else <c>null</c>.
        /// </summary>
        internal StringTable? CreatedStringTable =>
            Volatile.Read(ref m_callbackRequest)?.Execution.CreatedStringTable ??
            (Volatile.Read(ref m_cold) is { } cold ? Volatile.Read(ref cold.StringTable) : null);

        /// <summary>
        /// Defers a custom response header until the operation diagnostics are complete.
        /// </summary>
        internal void SetResponseHeaderFactory(StandardServer server, RequestHeader request)
        {
            Cold.HeaderServer = server;
            Cold.HeaderRequest = request;
        }

        /// <summary>
        /// Returns the same custom header to the budget calculation and the outgoing response.
        /// </summary>
        internal ResponseHeader? GetResponseHeader(OperationContext context)
        {
            if (m_cold is not { HeaderServer: { } server } cold)
            {
                return null;
            }
            return cold.ResponseHeader ??= server.CreateResponse(cold.HeaderRequest, context);
        }

        /// <summary>
        /// Starts the response byte budget of the service call: the results the call
        /// keeps for its response are charged against <paramref name="maxResponseBytes"/>
        /// while they are built, so a response that cannot fit the message size limit
        /// is refused before all of it is built. Zero or less disables the budget, which
        /// is the default: the services that send their results start it, in-process
        /// callers of the node managers do not.
        /// </summary>
        /// <param name="maxResponseBytes">The response size limit in bytes.</param>
        internal void StartResponseBudget(int maxResponseBytes)
        {
            // an unused budget is kept negated until the first charge.
            int budget = maxResponseBytes <= 0 ? kNoResponseBudget :
                maxResponseBytes == int.MaxValue ? -int.MaxValue : -(maxResponseBytes + 1);
            if (BudgetOwner is { } owner)
            {
                Volatile.Write(ref owner.Execution.m_responseBudget, budget);
            }
            else
            {
                Volatile.Write(ref m_responseBudget, budget);
            }
        }

        /// <summary>
        /// Starts a response byte budget that has nothing left before any result is
        /// charged, for a response whose reserved framing alone exceeds the message size
        /// limit: no result value fits, and the reserved framing that results do not use
        /// is not returned to it (<see cref="CreditResponse(long)"/>), because the deficit
        /// of the framing cannot be recorded.
        /// </summary>
        internal void StartExhaustedResponseBudget()
        {
            if (BudgetOwner is { } owner)
            {
                Volatile.Write(ref owner.Execution.m_responseBudget, kResponseBudgetExhausted);
            }
            else
            {
                Volatile.Write(ref m_responseBudget, kResponseBudgetExhausted);
            }
        }

        /// <summary>
        /// Whether the budget was started exhausted
        /// (<see cref="StartExhaustedResponseBudget"/>) and nothing was charged since:
        /// results may not use the framing reserved for them for values.
        /// </summary>
        internal bool ResponseBudgetExhausted => ReadResponseBudget() == kResponseBudgetExhausted;

        /// <summary>
        /// Whether the call has a response byte budget that nothing was charged against
        /// yet: a result that does not fit it cannot fit any response of the call.
        /// </summary>
        internal bool ResponseBudgetUnused
        {
            get
            {
                int current = ReadResponseBudget();
                return current < 0 && current != kResponseBudgetExceeded;
            }
        }

        /// <summary>
        /// Charges result bytes against the response byte budget.
        /// </summary>
        /// <param name="bytes">A lower bound of the encoded size of the result.</param>
        /// <returns><c>false</c> once the charged bytes exceed the budget.</returns>
        internal bool TryChargeResponse(long bytes)
        {
            return BudgetOwner is { } owner
                ? TryCharge(ref owner.Execution.m_responseBudget, bytes)
                : TryCharge(ref m_responseBudget, bytes);
        }

        /// <summary>
        /// Returns bytes to the response byte budget that it reserved for framing the
        /// response does not hold (the continuation point of a result that is complete).
        /// A budget that nothing was charged against stays unused, an exceeded budget
        /// stays exceeded.
        /// </summary>
        /// <param name="bytes">The reserved bytes the response does not hold.</param>
        internal void CreditResponse(long bytes)
        {
            if (bytes <= 0)
            {
                return;
            }
            if (BudgetOwner is { } owner)
            {
                Credit(ref owner.Execution.m_responseBudget, bytes);
            }
            else
            {
                Credit(ref m_responseBudget, bytes);
            }
        }

        /// <summary>
        /// The bytes left in the response byte budget, or -1 when the call has no budget.
        /// </summary>
        internal long ResponseBytesRemaining
        {
            get
            {
                int current = ReadResponseBudget();
                return current == kNoResponseBudget ? -1 :
                    current == kResponseBudgetExceeded ? 0 :
                    current < 0 ? -(long)current - 1L : current - 1L;
            }
        }

        /// <summary>
        /// Whether the results charged so far exceed the response byte budget.
        /// </summary>
        internal bool ResponseBudgetExceeded => ReadResponseBudget() == kResponseBudgetExceeded;

        /// <summary>
        /// The request context whose budget a per-callback context charges, or <c>null</c>
        /// when the context charges its own.
        /// </summary>
        private OperationContext? BudgetOwner => m_cold?.ResponseBudgetOwner;

        private int ReadResponseBudget()
        {
            return BudgetOwner is { } owner
                ? Volatile.Read(ref owner.Execution.m_responseBudget)
                : Volatile.Read(ref m_responseBudget);
        }

        private static bool TryCharge(ref int budget, long bytes)
        {
            int current = Volatile.Read(ref budget);
            while (true)
            {
                if (current == kNoResponseBudget)
                {
                    return true;
                }
                if (current == kResponseBudgetExceeded)
                {
                    return false;
                }
                if (bytes == 0)
                {
                    return true;
                }
                long remaining = (current < 0 ? -(long)current : current) - bytes;
                int next = remaining < 1 ? kResponseBudgetExceeded : (int)remaining;
                int observed = Interlocked.CompareExchange(ref budget, next, current);
                if (observed == current)
                {
                    return next != kResponseBudgetExceeded;
                }
                current = observed;
            }
        }

        private static void Credit(ref int budget, long bytes)
        {
            int current = Volatile.Read(ref budget);
            while (current != kNoResponseBudget &&
                current != kResponseBudgetExceeded &&
                current != kResponseBudgetExhausted)
            {
                long next = Math.Min(
                    (current < 0 ? -(long)current : current) + bytes,
                    int.MaxValue);
                int stored = current < 0 ? -(int)next : (int)next;
                int observed = Interlocked.CompareExchange(ref budget, stored, current);
                if (observed == current)
                {
                    return;
                }
                current = observed;
            }
        }

        /// <summary>
        /// Releases what the operation holds when its context is disposed: the callback link and
        /// admission, the request-tracking scope and completion, the routing pin, the Session-less
        /// lease and the system-context cache.
        /// </summary>
        /// <param name="owner">The context whose state this is.</param>
        internal void Release(OperationContext owner)
        {
            if (Interlocked.Exchange(ref m_callbackRequest, null) is not null)
            {
                Readiness = null;
                NodeManagerCallbackPermit = null;
            }
            try
            {
                if (Volatile.Read(ref m_cold) is { } scopeCold)
                {
                    Interlocked.Exchange(ref scopeCold.RequestScope, null)?.Dispose();
                }
                Interlocked.Exchange(ref m_requestCompletion, null)?.CompleteAttachedRequest(owner);
            }
            finally
            {
                try
                {
                    ReleaseRoutingPin();
                }
                finally
                {
                    if (Volatile.Read(ref m_routingCohort) is null)
                    {
                        RoutingSnapshot = null;
                    }
                    try
                    {
                        if (Volatile.Read(ref m_cold) is { } leaseCold)
                        {
                            Interlocked.Exchange(ref leaseCold.SessionlessLease, null)?.Dispose();
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref m_firstSystemContext, null);
                        if (Volatile.Read(ref m_cold) is { } cacheCold)
                        {
                            cacheCold.HeaderServer = null;
                            cacheCold.HeaderRequest = null;
                            cacheCold.ResponseHeader = null;
                            Interlocked.Exchange(ref cacheCold.SystemContextCache, null);
                            Interlocked.Exchange(ref cacheCold.SystemContextList, null);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Pins the current routing view once for this request before admission or service callbacks run.
        /// Subsequent calls are no-ops and do not replace the view.
        /// </summary>
        /// <param name="routingTable">The routing table providing the current published view.</param>
        internal void PinRouting(NodeManagerRoutingTable routingTable)
        {
            if (Volatile.Read(ref m_callbackRequest) is { } request)
            {
                request.Execution.PinRouting(routingTable);
                return;
            }
            if (routingTable is null)
            {
                throw new ArgumentNullException(nameof(routingTable));
            }
            var spinWait = new SpinWait();
            while (true)
            {
                RoutingCohort? cohort = Volatile.Read(ref m_routingCohort);
                if (cohort is not null)
                {
                    cohort.PinRouting(routingTable);
                    return;
                }
                m_cold?.BeforeRoutingBootstrap?.Invoke();
                int state = Volatile.Read(ref m_routingPinState);
                if (state == kRoutingPinReleased)
                {
                    throw new ObjectDisposedException(nameof(OperationContext));
                }
                if (state is kRoutingPinAcquiring or kRoutingPinTemporary or kRoutingPinDisposedActive or
                    kRoutingPinCohortIdle or kRoutingPinCohortOwned)
                {
                    spinWait.SpinOnce();
                    continue;
                }
                if (state == kRoutingPinActive)
                {
                    return;
                }
                if (Interlocked.CompareExchange(
                    ref m_routingPinState,
                    kRoutingPinAcquiring,
                    kRoutingPinUnclaimed) == kRoutingPinUnclaimed)
                {
                    break;
                }
            }

            AcquireRoutingPin(routingTable, kRoutingPinActive);
        }

        /// <summary>
        /// Enters a service view without transferring a borrowed context's pin to its caller.
        /// Overlapping and nested calls share the view until quiescence; continuous overlap can extend it.
        /// </summary>
        /// <param name="owner">The context whose state this is.</param>
        /// <param name="routingTable">The routing table providing the published view.</param>
        /// <returns>The scope releasing this service's temporary ownership.</returns>
        internal RoutingScope CaptureRouting(OperationContext owner, NodeManagerRoutingTable routingTable)
        {
            if (Volatile.Read(ref m_callbackRequest) is { } request)
            {
                return request.Execution.CaptureRouting(request, routingTable);
            }
            if (routingTable is null)
            {
                throw new ArgumentNullException(nameof(routingTable));
            }
            var spinWait = new SpinWait();
            while (true)
            {
                RoutingCohort? cohort = Volatile.Read(ref m_routingCohort);
                if (cohort is not null)
                {
                    return cohort.Enter(routingTable);
                }
                m_cold?.BeforeRoutingBootstrap?.Invoke();
                int state = Volatile.Read(ref m_routingPinState);
                if (state == kRoutingPinReleased)
                {
                    throw new ObjectDisposedException(nameof(OperationContext));
                }
                if (state is kRoutingPinAcquiring or kRoutingPinTemporary or kRoutingPinDisposedActive or
                    kRoutingPinCohortIdle or kRoutingPinCohortOwned)
                {
                    spinWait.SpinOnce();
                    continue;
                }
                if (state == kRoutingPinActive)
                {
                    return default;
                }
                if (Interlocked.CompareExchange(
                    ref m_routingPinState, kRoutingPinAcquiring, kRoutingPinUnclaimed) != kRoutingPinUnclaimed)
                {
                    continue;
                }
                try
                {
                    return new RoutingCohort(owner).Enter(routingTable);
                }
                catch
                {
                    _ = Interlocked.CompareExchange(
                        ref m_routingPinState, kRoutingPinUnclaimed, kRoutingPinAcquiring);
                    throw;
                }
            }
        }

        /// <summary>
        /// Acquires an epoch slot after the caller has reserved pin initialization.
        /// </summary>
        private void AcquireRoutingPin(NodeManagerRoutingTable routingTable, int state)
        {
            AddressSpaceEpoch? epoch = null;
            int slot = -1;
            try
            {
                (NodeManagerRoutingTable.RoutingSnapshot snapshot, AddressSpaceEpoch pinnedEpoch, int pinSlot) =
                    routingTable.PinCurrent();
                epoch = pinnedEpoch;
                slot = pinSlot;
                m_routingEpoch = pinnedEpoch;
                m_routingPinSlot = pinSlot;
                RoutingSnapshot = snapshot;
                Volatile.Write(ref m_routingPinState, state);
            }
            catch
            {
                if (epoch is not null && slot >= 0)
                {
                    epoch.Exit(slot);
                }
                m_routingEpoch = null;
                m_routingPinSlot = -1;
                RoutingSnapshot = null;
                _ = Interlocked.CompareExchange(
                    ref m_routingPinState,
                    kRoutingPinUnclaimed,
                    kRoutingPinAcquiring);
                throw;
            }
        }

        private void ReleaseRoutingPin()
        {
            var spinWait = new SpinWait();
            while (true)
            {
                RoutingCohort? cohort = Volatile.Read(ref m_routingCohort);
                if (cohort is not null)
                {
                    cohort.DisposeContext();
                    return;
                }
                m_cold?.BeforeRoutingBootstrap?.Invoke();
                int state = Volatile.Read(ref m_routingPinState);
                if (state == kRoutingPinReleased)
                {
                    return;
                }
                if (state is kRoutingPinAcquiring or kRoutingPinTemporary or kRoutingPinDisposedActive or
                    kRoutingPinCohortIdle or kRoutingPinCohortOwned)
                {
                    spinWait.SpinOnce();
                    continue;
                }
                if (Interlocked.CompareExchange(
                    ref m_routingPinState,
                    kRoutingPinReleased,
                    state) != state)
                {
                    continue;
                }
                if (state == kRoutingPinActive)
                {
                    AddressSpaceEpoch? epoch = m_routingEpoch;
                    int slot = m_routingPinSlot;
                    m_routingEpoch = null;
                    m_routingPinSlot = -1;
                    if (epoch is null || slot < 0)
                    {
                        throw new InvalidOperationException("An active routing pin has no epoch slot.");
                    }
                    epoch.Exit(slot);
                }
                return;
            }
        }

        /// <summary>
        /// Attaches the scope that tracks this request while it executes, so that disposing the
        /// context completes the request.
        /// </summary>
        /// <param name="requestScope">The scope that tracks the request.</param>
        internal void AttachRequestScope(IDisposable requestScope)
        {
            Cold.RequestScope = requestScope;
        }

        /// <summary>
        /// Attaches the request manager that tracks this request while it executes, for a
        /// request that needs no scope object (see
        /// <see cref="RequestManager.AttachRequestScope(OperationContext)"/>), so that disposing
        /// the context completes the request exactly once.
        /// </summary>
        /// <param name="requestManager">The request manager the request was registered with.</param>
        internal void AttachRequestCompletion(RequestManager requestManager)
        {
            m_requestCompletion = requestManager;
        }

        /// <summary>
        /// Attaches the capacity a Session-less request holds in the Session-less request budget, so
        /// that disposing the context returns it however the request ends.
        /// </summary>
        /// <param name="lease">The lease to dispose with the context.</param>
        internal void AttachSessionlessLease(IDisposable lease)
        {
            Cold.SessionlessLease = lease;
        }

        /// <summary>
        /// Uses weakly keyed system-context copies for a subscriber context retained by a session
        /// or monitored item.
        /// </summary>
        internal void EnableWeakSystemContextCache()
        {
            Interlocked.Exchange(ref m_weakSystemContextCache, 1);
            Interlocked.Exchange(ref m_firstSystemContext, null);
            if (Volatile.Read(ref m_cold) is { } cold)
            {
                Interlocked.Exchange(ref cold.SystemContextList, null);
            }
        }

        /// <summary>
        /// Returns a copy of a node manager's system context bound to <paramref name="owner"/>,
        /// reusing the copy made for the previous call with the same template.
        /// </summary>
        /// <remarks>
        /// Node manager service calls and their per-node callbacks (permission and node
        /// metadata, reference descriptions) otherwise clone the system context once for
        /// every call or node of a request. The copies are equal for one request and
        /// node manager, so one copy is kept per template. A request that touches several
        /// node managers keeps one copy for each live template, so they do not evict each other.
        /// An ordinary request owning a routing pin retains its copies until disposal, alongside
        /// its pinned manager generations. Unpinned and borrowed operations weakly key copies
        /// beyond the first. Shared subscriber operations weakly key every copy so retired
        /// templates can be collected while the operation remains live. Copies cached before
        /// pinning keep their identity and weak ownership. Disposing releases the cache.
        /// </remarks>
        /// <param name="owner">The context whose state this is; the copies are bound to it.</param>
        /// <param name="template">The node manager's system context.</param>
        internal ServerSystemContext GetSystemContext(OperationContext owner, ServerSystemContext template)
        {
            if (Volatile.Read(ref m_weakSystemContextCache) == 0)
            {
                // Ordinary request contexts keep their first copy directly, avoiding a cache entry
                // on the single-manager hot path. Shared subscriber contexts use weak keys instead.
                ServerSystemContext? first = Volatile.Read(ref m_firstSystemContext);
                if (first != null && ReferenceEquals(first.CopiedFrom, template))
                {
                    return first;
                }

                if (first == null)
                {
                    ServerSystemContext firstCopy = template.Copy(owner);
                    firstCopy.CopiedFrom = template;

                    // a concurrent caller may have published a copy for another template.
                    first = Interlocked.CompareExchange(ref m_firstSystemContext, firstCopy, null);
                    if (Volatile.Read(ref m_weakSystemContextCache) != 0)
                    {
                        Interlocked.CompareExchange(ref m_firstSystemContext, null, firstCopy);
                    }
                    if (first == null || ReferenceEquals(first.CopiedFrom, template))
                    {
                        return first ?? firstCopy;
                    }
                }

                if (Volatile.Read(ref m_routingPinState) == kRoutingPinActive &&
                    (Volatile.Read(ref m_cold) is not { } listedCold ||
                     Volatile.Read(ref listedCold.SystemContextCache) is null))
                {
                    return GetListedSystemContext(owner, template);
                }
            }

            ColdState cacheCold = Cold;
            SystemContextCache? cache = Volatile.Read(ref cacheCold.SystemContextCache);
            if (cache != null && cache.Contexts.TryGetValue(template, out ServerSystemContext? cachedCopy))
            {
                return cachedCopy;
            }

            if (cache is null)
            {
                SystemContextCache candidate = new();
                cache = Interlocked.CompareExchange(ref cacheCold.SystemContextCache, candidate, null) ?? candidate;
            }

            lock (cache.Lock)
            {
                if (cache.Contexts.TryGetValue(template, out cachedCopy))
                {
                    return cachedCopy;
                }

                ServerSystemContext copy = template.Copy(owner);
                copy.CopiedFrom = template;
                cache.Contexts.Add(template, copy);
                return copy;
            }
        }

        /// <summary>
        /// Returns the copy for a template after the first of a request owning its routing pin.
        /// </summary>
        /// <remarks>
        /// A per-request <see cref="ConditionalWeakTable{TKey, TValue}"/> made every request
        /// served by two node managers allocate a finalizable container and dependent handles,
        /// which multiplied the gen0 mark time. Entries are immutable and prepended with a
        /// compare-and-swap; a caller that loses the race looks the template up again, so
        /// concurrent callers share one copy per template.
        /// </remarks>
        private ServerSystemContext GetListedSystemContext(OperationContext owner, ServerSystemContext template)
        {
            ColdState cold = Cold;
            SystemContextEntry? head = Volatile.Read(ref cold.SystemContextList);
            ServerSystemContext? copy = null;
            while (true)
            {
                for (SystemContextEntry? entry = head; entry != null; entry = entry.Next)
                {
                    if (ReferenceEquals(entry.Template, template))
                    {
                        return entry.Copy;
                    }
                }

                if (copy == null)
                {
                    copy = template.Copy(owner);
                    copy.CopiedFrom = template;
                }

                var added = new SystemContextEntry(template, copy, head);
                SystemContextEntry? current = Interlocked.CompareExchange(ref cold.SystemContextList, added, head);
                if (ReferenceEquals(current, head))
                {
                    if (Volatile.Read(ref m_weakSystemContextCache) != 0)
                    {
                        Interlocked.CompareExchange(ref cold.SystemContextList, null, added);
                    }
                    return copy;
                }

                // another caller prepended entries: search them before adding this copy.
                head = current;
            }
        }

        /// <summary>
        /// Returns the namespace default permissions remembered for this service
        /// request by <see cref="SetDefaultPermissions(OperationContext, NamespaceDefaultPermissions)"/>.
        /// </summary>
        /// <remarks>
        /// Permission checks read the DefaultAccessRestrictions, DefaultRolePermissions
        /// and DefaultUserRolePermissions of the node's namespace for every node of a
        /// request. Static defaults are remembered server-wide by
        /// <see cref="NamespaceDefaultPermissionCache"/>; this cache keeps the defaults
        /// that depend on the caller (read callbacks) for one service request. Contexts
        /// that are not a service request (monitored item and session contexts, which can
        /// be kept for a long time) remember nothing here, so a changed dynamic default
        /// applies to them at once. The first namespace of a request is kept in a field of
        /// its own, so a request over one namespace allocates no index. The others are
        /// indexed by namespace index: a slot array for the first
        /// <see cref="kDefaultPermissionSlots"/> namespaces, sized to the highest index seen,
        /// and a concurrent dictionary beyond it.
        /// </remarks>
        internal bool TryGetDefaultPermissions(
            ushort namespaceIndex,
            out NamespaceDefaultPermissions permissions)
        {
            StrongBox<NamespaceDefaultPermissions>? entry = Volatile.Read(ref m_firstDefaultPermissions);
            if (entry != null && entry.Value.NamespaceIndex == namespaceIndex)
            {
                // the first namespace of the request
            }
            else if (namespaceIndex < kDefaultPermissionSlots)
            {
                entry = null;
                StrongBox<NamespaceDefaultPermissions>?[]? slots = Volatile.Read(ref m_cold) is { } slotCold
                    ? Volatile.Read(ref slotCold.DefaultPermissionSlots)
                    : null;
                if (slots != null && namespaceIndex < slots.Length)
                {
                    entry = Volatile.Read(ref slots[namespaceIndex]);
                }
            }
            else
            {
                entry = null;
                ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>? overflow =
                    Volatile.Read(ref m_cold) is { } overflowCold
                        ? Volatile.Read(ref overflowCold.DefaultPermissionOverflow)
                        : null;
                overflow?.TryGetValue(namespaceIndex, out entry);
            }

            if (entry != null && entry.Value.Generation == NamespaceDefaultPermissionReader.Generation)
            {
                permissions = entry.Value;
                return true;
            }

            permissions = default;
            return false;
        }

        /// <summary>
        /// Remembers the namespace default permissions for the rest of this service request.
        /// Node managers can validate nodes of one request concurrently: each slot is replaced
        /// as a whole, and a lost update only costs a second read.
        /// </summary>
        /// <param name="owner">The context whose state this is.</param>
        /// <param name="permissions">The defaults to remember.</param>
        internal void SetDefaultPermissions(OperationContext owner, NamespaceDefaultPermissions permissions)
        {
            if (IsRemembered(owner, permissions))
            {
                Remember(new StrongBox<NamespaceDefaultPermissions>(permissions));
            }
        }

        /// <summary>
        /// Remembers namespace default permissions held in a box that is shared and never
        /// changed: defaults without role entries are the same for every caller, so requests
        /// share one box instead of allocating one each.
        /// </summary>
        /// <param name="owner">The context whose state this is.</param>
        /// <param name="shared">The shared box of the defaults to remember.</param>
        internal void SetDefaultPermissions(OperationContext owner, StrongBox<NamespaceDefaultPermissions> shared)
        {
            if (IsRemembered(owner, shared.Value))
            {
                Remember(shared);
            }
        }

        /// <summary>
        /// Whether this context remembers the given defaults: only a service request
        /// (<see cref="OperationContext.RequestType"/> other than Unknown) does.
        /// </summary>
        /// <param name="owner">The context whose state this is.</param>
        /// <param name="permissions">The defaults.</param>
        internal bool IsRemembered(OperationContext owner, in NamespaceDefaultPermissions permissions)
        {
            return owner.RequestType != RequestType.Unknown &&
                !(Volatile.Read(ref m_cold)?.DefaultPermissionCacheDisabled ?? false) &&
                StatusCode.IsGood(permissions.Status) &&
                permissions.Generation == NamespaceDefaultPermissionReader.Generation;
        }

        /// <summary>
        /// Stores an entry: in the field of the first namespace, else by namespace index.
        /// </summary>
        private void Remember(StrongBox<NamespaceDefaultPermissions> entry)
        {
            ushort namespaceIndex = entry.Value.NamespaceIndex;
            StrongBox<NamespaceDefaultPermissions>? first = Volatile.Read(ref m_firstDefaultPermissions);
            if (first == null)
            {
                first = Interlocked.CompareExchange(ref m_firstDefaultPermissions, entry, null);
                if (first == null)
                {
                    return;
                }
            }

            if (first.Value.NamespaceIndex == namespaceIndex)
            {
                Volatile.Write(ref m_firstDefaultPermissions, entry);
                return;
            }

            if (namespaceIndex < kDefaultPermissionSlots)
            {
                StrongBox<NamespaceDefaultPermissions>?[] slots = GetDefaultPermissionSlots(namespaceIndex);

                Volatile.Write(ref slots[namespaceIndex], entry);
                return;
            }

            ColdState cold = Cold;
            ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>? overflow =
                Volatile.Read(ref cold.DefaultPermissionOverflow);
            if (overflow == null)
            {
                overflow = new ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>();
                overflow = Interlocked.CompareExchange(ref cold.DefaultPermissionOverflow, overflow, null) ?? overflow;
            }

            overflow[namespaceIndex] = entry;
        }

        /// <summary>
        /// Returns a slot array that holds <paramref name="namespaceIndex"/>, sized to the
        /// highest index seen so a request over a few low namespaces allocates little. A
        /// store into an array that a concurrent grow just replaced is lost; that only costs
        /// a second read.
        /// </summary>
        private StrongBox<NamespaceDefaultPermissions>?[] GetDefaultPermissionSlots(ushort namespaceIndex)
        {
            ColdState cold = Cold;
            while (true)
            {
                StrongBox<NamespaceDefaultPermissions>?[]? slots = Volatile.Read(ref cold.DefaultPermissionSlots);
                if (slots != null && namespaceIndex < slots.Length)
                {
                    return slots;
                }

                int length = slots?.Length ?? 4;
                while (length <= namespaceIndex)
                {
                    length *= 2;
                }

                var grown = new StrongBox<NamespaceDefaultPermissions>?[Math.Min(length, kDefaultPermissionSlots)];
                if (slots != null)
                {
                    for (int ii = 0; ii < slots.Length; ii++)
                    {
                        grown[ii] = Volatile.Read(ref slots[ii]);
                    }
                }

                if (ReferenceEquals(Interlocked.CompareExchange(ref cold.DefaultPermissionSlots, grown, slots), slots))
                {
                    return grown;
                }
            }
        }

        /// <summary>
        /// Stops this context from remembering namespace defaults. Contexts that outlive a
        /// single service request, such as subscriber contexts created with a request type,
        /// call it so dynamic namespace defaults are read again on every check.
        /// </summary>
        internal void DisableDefaultPermissionCache()
        {
            ColdState cold = Cold;
            cold.DefaultPermissionCacheDisabled = true;
            Volatile.Write(ref m_firstDefaultPermissions, null);
            Volatile.Write(ref cold.DefaultPermissionSlots, null);
            Volatile.Write(ref cold.DefaultPermissionOverflow, null);
        }

        /// <summary>
        /// Releases temporary service ownership without changing the execution context.
        /// </summary>
        internal readonly struct RoutingScope : IDisposable
        {
            /// <summary>
            /// Creates a scope owning one admission to a borrowed context's routing cohort.
            /// </summary>
            internal RoutingScope(IDisposable cohortScope)
            {
                m_cohortScope = cohortScope;
            }

            /// <summary>
            /// Releases temporary ownership exactly once.
            /// </summary>
            public void Dispose()
            {
                m_cohortScope?.Dispose();
            }

            /// <summary>The idempotent admission owned by a borrowed service scope.</summary>
            private readonly IDisposable? m_cohortScope;
        }

        /// <summary>
        /// Serializes borrowed-context ownership without locking ordinary request-owned service dispatch.
        /// </summary>
        private sealed class RoutingCohort
        {
            /// <summary>
            /// Creates the ownership state for a context's first borrowed service call.
            /// </summary>
            public RoutingCohort(OperationContext context)
            {
                m_context = context;
            }

            /// <summary>
            /// Joins the current view or pins a fresh view after the previous cohort drained.
            /// </summary>
            public RoutingScope Enter(NodeManagerRoutingTable routingTable)
            {
                lock (m_lock)
                {
                    ThrowIfDisposed();
                    ref RequestExecutionState state = ref m_context.Execution;
                    var scope = new CohortScope(this);
                    if (m_activeScopes == 0 && !m_contextOwned)
                    {
                        state.AcquireRoutingPin(routingTable, kRoutingPinTemporary);
                    }
                    m_activeScopes++;
                    Volatile.Write(ref state.m_routingCohort, this);
                    return new RoutingScope(scope);
                }
            }

            /// <summary>
            /// Transfers the current view to explicit context ownership without replacing it.
            /// </summary>
            public void PinRouting(NodeManagerRoutingTable routingTable)
            {
                lock (m_lock)
                {
                    ThrowIfDisposed();
                    if (!m_contextOwned)
                    {
                        ref RequestExecutionState state = ref m_context.Execution;
                        if (m_activeScopes == 0)
                        {
                            state.AcquireRoutingPin(routingTable, kRoutingPinCohortOwned);
                        }
                        m_contextOwned = true;
                        Volatile.Write(ref state.m_routingPinState, kRoutingPinCohortOwned);
                    }
                }
            }

            /// <summary>
            /// Rejects new scopes and releases the epoch after any active scopes finish.
            /// </summary>
            public void DisposeContext()
            {
                lock (m_lock)
                {
                    m_disposed = true;
                    m_contextOwned = false;
                    if (m_activeScopes == 0)
                    {
                        ReleasePin();
                    }
                    else
                    {
                        Volatile.Write(ref m_context.Execution.m_routingPinState, kRoutingPinDisposedActive);
                    }
                }
            }

            /// <summary>
            /// Releases the last temporary owner without making the reusable context terminal.
            /// </summary>
            private void Exit()
            {
                lock (m_lock)
                {
                    m_activeScopes--;
                    if (m_activeScopes == 0 && !m_contextOwned)
                    {
                        ReleasePin();
                    }
                }
            }

            /// <summary>
            /// Clears the selected view and exits its epoch slot exactly once.
            /// </summary>
            private void ReleasePin()
            {
                ref RequestExecutionState state = ref m_context.Execution;
                AddressSpaceEpoch? epoch = state.m_routingEpoch;
                int slot = state.m_routingPinSlot;
                state.m_routingEpoch = null;
                state.m_routingPinSlot = -1;
                state.RoutingSnapshot = null;
                Volatile.Write(
                    ref state.m_routingPinState, m_disposed ? kRoutingPinReleased : kRoutingPinCohortIdle);
                if (epoch is not null)
                {
                    epoch.Exit(slot);
                }
            }

            /// <summary>
            /// Rejects pin acquisition after context disposal, even while old scopes still own a view.
            /// </summary>
            private void ThrowIfDisposed()
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(OperationContext));
                }
            }

            /// <summary>
            /// Releases one cohort admission once even if a routing scope is copied or disposed twice.
            /// </summary>
            private sealed class CohortScope : IDisposable
            {
                /// <summary>
                /// Creates one service admission.
                /// </summary>
                public CohortScope(RoutingCohort cohort)
                {
                    m_cohort = cohort;
                }

                /// <inheritdoc/>
                public void Dispose()
                {
                    Interlocked.Exchange(ref m_cohort, null)?.Exit();
                }

                /// <summary>The cohort awaiting this admission's release.</summary>
                private RoutingCohort? m_cohort;
            }

            /// <summary>The context whose identity and selected view remain unchanged.</summary>
            private readonly OperationContext m_context;

            /// <summary>Serializes acquisition, explicit ownership, and scope release.</summary>
            private readonly System.Threading.Lock m_lock = new();

            /// <summary>The number of service scopes still using the selected view.</summary>
            private int m_activeScopes;

            /// <summary>Whether an explicit pin keeps the view after the last service returns.</summary>
            private bool m_contextOwned;

            /// <summary>Whether disposal forbids new admissions.</summary>
            private bool m_disposed;
        }

        /// <summary>
        /// An immutable system context copy and its template in the list of an ordinary request context.
        /// </summary>
        private sealed class SystemContextEntry
        {
            public SystemContextEntry(
                ServerSystemContext template,
                ServerSystemContext copy,
                SystemContextEntry? next)
            {
                Template = template;
                Copy = copy;
                Next = next;
            }

            public ServerSystemContext Template { get; }

            public ServerSystemContext Copy { get; }

            public SystemContextEntry? Next { get; }
        }

        /// <summary>
        /// Holds weakly keyed system-context copies beyond the first request copy, or all copies
        /// for a shared subscriber context.
        /// </summary>
        private sealed class SystemContextCache
        {
            /// <summary>
            /// Synchronizes cache misses so concurrent calls create one copy per template.
            /// </summary>
            public System.Threading.Lock Lock { get; } = new();

            /// <summary>
            /// Stores copies without keeping retired templates alive, even though each copy points back
            /// to its template.
            /// </summary>
            public ConditionalWeakTable<ServerSystemContext, ServerSystemContext> Contexts { get; } = new();
        }

        /// <summary>
        /// Gets the cold state, creating it on first use. Concurrent callers share one instance.
        /// </summary>
        private ColdState Cold
        {
            get
            {
                ColdState? cold = Volatile.Read(ref m_cold);
                if (cold != null)
                {
                    return cold;
                }
                cold = new ColdState();
                return Interlocked.CompareExchange(ref m_cold, cold, null) ?? cold;
            }
        }

        /// <summary>
        /// The fields that a plain service request (Read, Write, Call, Browse on one node manager)
        /// never sets: callback, history and node-management state, session establishment details,
        /// the caches beyond the first node manager and namespace, and test hooks.
        /// </summary>
        /// <remarks>
        /// One context is created per service request; keeping these fields out of it keeps it at
        /// 208 instead of 336 bytes on the hot path (64-bit). The fields are read and written with
        /// the same atomic operations as when they were fields of the context.
        /// </remarks>
        private sealed class ColdState
        {
            public SessionContinuationPoints.HistoryFlow HistoryFlow;
            public NodeId ActivationTargetSessionId;
            public NodeManagerDecisionContext? PublicationDecision;
            public NodeManagerCallbackPermit? NodeManagerCallbackPermit;
            public NodeManagerReadinessScope? Readiness;

            /// <summary>The diagnostic strings, created on first use: most requests write none.</summary>
            public StringTable? StringTable;

            public StandardServer? HeaderServer;
            public RequestHeader? HeaderRequest;
            public ResponseHeader? ResponseHeader;

            /// <summary>The request context whose budget a per-callback context charges.</summary>
            public OperationContext? ResponseBudgetOwner;
            public IDisposable? RequestScope;
            public IDisposable? SessionlessLease;

            /// <summary>The construction-bound null-cohort routing checkpoint.</summary>
            public Action? BeforeRoutingBootstrap;
            public SystemContextCache? SystemContextCache;

            /// <summary>The copies after the first of a request owning its routing pin, newest first.</summary>
            public SystemContextEntry? SystemContextList;
            public StrongBox<NamespaceDefaultPermissions>?[]? DefaultPermissionSlots;
            public ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>? DefaultPermissionOverflow;
            public bool DefaultPermissionCacheDisabled;
            public bool ClientCertificateErrorAccepted;
            public TranslateBrowsePathBudget? TranslateBudget;
        }

        /// <summary>The request context a node-management callback context runs for.</summary>
        private OperationContext? m_callbackRequest;

        /// <summary>The request manager that completes the request when the context is disposed.</summary>
        private RequestManager? m_requestCompletion;
        private NodeManagerRoutingTable.RoutingSnapshot? m_routingSnapshot;
        private AddressSpaceEpoch? m_routingEpoch;
        private RoutingCohort? m_routingCohort;

        /// <summary>The system context copy of the first node manager the request called.</summary>
        private ServerSystemContext? m_firstSystemContext;
        private StrongBox<NamespaceDefaultPermissions>? m_firstDefaultPermissions;

        /// <summary>
        /// The state that only some operations set, created on first use; see <see cref="ColdState"/>.
        /// </summary>
        private ColdState? m_cold;

        /// <summary>
        /// The response byte budget: <see cref="kNoResponseBudget"/>, the bytes left plus
        /// one (negated while nothing was charged), or <see cref="kResponseBudgetExceeded"/>.
        /// </summary>
        private int m_responseBudget;

        /// <summary>The epoch slot of the routing pin; meaningful only while an epoch is held.</summary>
        private int m_routingPinSlot;
        private int m_routingPinState;
        private int m_weakSystemContextCache;

        private const int kNoResponseBudget = 0;
        private const int kResponseBudgetExceeded = int.MinValue;

        /// <summary>
        /// An unused budget with no bytes left, which only
        /// <see cref="StartExhaustedResponseBudget"/> starts: every other unused budget
        /// has at least one byte left.
        /// </summary>
        private const int kResponseBudgetExhausted = -1;
        private const int kDefaultPermissionSlots = 64;
        private const int kRoutingPinUnclaimed = 0;
        private const int kRoutingPinAcquiring = 1;
        private const int kRoutingPinActive = 2;
        private const int kRoutingPinReleased = 3;
        private const int kRoutingPinTemporary = 4;
        private const int kRoutingPinDisposedActive = 5;
        // Once installed, a cohort never reuses states accepted by stale null-cohort bootstrap paths.
        private const int kRoutingPinCohortIdle = 6;
        private const int kRoutingPinCohortOwned = 7;
    }
}
