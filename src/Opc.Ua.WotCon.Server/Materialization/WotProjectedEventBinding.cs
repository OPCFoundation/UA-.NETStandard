// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Bindings;

namespace Opc.Ua.WotCon.Server.Materialization
{
    /// <summary>
    /// One local event declaration and its bounded, generation-owned occurrence
    /// evidence. Action routability does not determine identity ownership.
    /// </summary>
    internal sealed partial class WotProjectedEventBinding
    {
        /// <summary>
        /// Initializes a new <c>WotProjectedEventBinding</c> instance.
        /// </summary>
        /// <param name="context">The system context used to initialize the instance.</param>
        /// <param name="source">The WoT projected event source used to initialize the instance.</param>
        /// <param name="notifier">The notifier used to initialize the instance.</param>
        /// <param name="eventTypeId">The event type ID used to initialize the instance.</param>
        /// <param name="condition">The condition used to initialize the instance.</param>
        /// <param name="sourceCondition">The source condition used to initialize the instance.</param>
        /// <param name="maxRoutes">The max routes used to initialize the instance.</param>
        /// <param name="timeProvider">The time provider used to initialize the instance.</param>
        /// <param name="resourceXid">The resource xid used to initialize the instance.</param>
        /// <param name="jsonPointer">The JSON pointer used to initialize the instance.</param>
        /// <param name="routeRegistry">The route registry used to initialize the instance.</param>
        /// <param name="identityMode">The identity mode used to initialize the instance.</param>
        /// <param name="isCondition">The condition flag used to initialize <c>WotProjectedEventBinding</c>.</param>
        /// <param name="createCondition">The create condition used to initialize the instance.</param>
        /// <param name="nativePublication">
        /// The native-publication flag used to initialize <c>WotProjectedEventBinding</c>.
        /// </param>
        /// <param name="eventManager">The event manager used to initialize the instance.</param>
        /// <param name="requireServerIdentityAdmission">
        /// The require-server-identity-admission flag used to initialize <c>WotProjectedEventBinding</c>.
        /// </param>
        public WotProjectedEventBinding(
            ISystemContext context,
            WotProjectedEventSource source,
            BaseObjectState notifier,
            NodeId eventTypeId,
            ConditionState? condition,
            ExpandedNodeId sourceCondition,
            int maxRoutes,
            TimeProvider timeProvider,
            string resourceXid,
            string jsonPointer,
            WotProjectedEventRouteRegistry routeRegistry,
            WoTEventIdentityModeEnum identityMode = WoTEventIdentityModeEnum.LocalReEmission,
            bool isCondition = false,
            Func<NodeId, CancellationToken, ValueTask<ConditionState>>? createCondition = null,
            bool nativePublication = true,
            EventManager? eventManager = null,
            bool requireServerIdentityAdmission = false)
        {
            if (identityMode is not (WoTEventIdentityModeEnum.LocalReEmission or
                WoTEventIdentityModeEnum.TransparentForwarding))
            {
                throw new ArgumentOutOfRangeException(nameof(identityMode));
            }
            m_context = context;
            Source = source;
            Notifier = notifier;
            EventTypeId = eventTypeId;
            Condition = condition;
            IsCondition = isCondition || condition is not null;
            m_createCondition = createCondition;
            m_nativePublication = nativePublication;
            m_eventManager = eventManager ?? (context as ServerSystemContext)?.Server.EventManager;
            m_requireServerIdentityAdmission = requireServerIdentityAdmission;
            SourceCondition = sourceCondition;
            m_maxRoutes = maxRoutes;
            m_timeProvider = timeProvider;
            ResourceXid = resourceXid;
            JsonPointer = jsonPointer;
            m_routeRegistry = routeRegistry;
            IdentityMode = identityMode;
            m_valueContext = new ServiceMessageContext(context.Telemetry, context.EncodeableFactory)
            {
                NamespaceUris = context.NamespaceUris,
                ServerUris = context.ServerUris
            };
            WotEventSelection selection = source.Form.EventSelection ?? WotEventSelection.Default;
            ArrayOf<ArrayOf<string>> members = WotEventSelectClauses.GetMaterializedMemberPaths(selection.Clauses);
            var fields = new Field[selection.Clauses.Count];
            for (int i = 0; i < fields.Length; i++)
            {
                WotResolvedEventSelectClause clause = selection.Clauses[i];
                ArrayOf<QualifiedName> path = clause.PathElements
                    .ConvertAll(element => WotBindingValueMapper.ResolveBrowseName(element, context.NamespaceUris));
                fields[i] = new Field(members[i], path);
                if (path.Count == 1 && path[0] == QualifiedName.From(Ua.BrowseNames.EventId))
                {
                    m_eventIdMemberPath = members[i];
                }
            }
            m_fields = fields;
            if (IsCondition && !m_nativePublication && m_eventIdMemberPath.Count == 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    "A projected Condition must select the namespace-zero EventId.");
            }
            if (IsCondition &&
                !m_nativePublication &&
                !m_fields.Contains(field => field.Path.Count == 0) &&
                !CanIdentifyConditionWithoutField())
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    "A broad event notifier requires a selected ConditionId to route Condition actions.");
            }
        }

        /// <summary>
        /// Gets the source subscription shared by this projected event binding.
        /// </summary>
        public WotProjectedEventSource Source { get; }

        /// <summary>
        /// Gets the local notifier used to publish projected events.
        /// </summary>
        public BaseObjectState Notifier { get; }

        /// <summary>
        /// Gets the local event type used by this binding.
        /// </summary>
        public NodeId EventTypeId { get; }

        /// <summary>
        /// Gets the projected condition state, when the binding represents a condition.
        /// </summary>
        public ConditionState? Condition { get; }

        /// <summary>
        /// Gets the is condition for <c>WotProjectedEventBinding</c>.
        /// </summary>
        public bool IsCondition { get; }

        /// <summary>
        /// Gets the registry resource identity associated with the event affordance.
        /// </summary>
        public string ResourceXid { get; }

        /// <summary>
        /// Gets the document pointer identifying the event affordance.
        /// </summary>
        public string JsonPointer { get; }

        /// <summary>
        /// Gets the source condition for <c>WotProjectedEventBinding</c>.
        /// </summary>
        public ExpandedNodeId SourceCondition { get; }

        /// <summary>
        /// Gets the identity mode for <c>WotProjectedEventBinding</c>.
        /// </summary>
        public WoTEventIdentityModeEnum IdentityMode { get; }

        /// <summary>
        /// Gets whether the binding currently has a bad failure status.
        /// </summary>
        public bool IsFaulted
        {
            get
            {
                lock (m_gate)
                {
                    return StatusCode.IsBad(m_failureStatus);
                }
            }
        }

        /// <summary>
        /// Rejects operations when the projected event binding is unavailable.
        /// </summary>
        public void EnsureAvailable()
        {
            lock (m_gate)
            {
                EnsureAvailableCore();
            }
        }

        /// <summary>
        /// Projects a WoT notification into an event state, or returns null when nothing is emitted.
        /// </summary>
        /// <param name="notification">The WoT notification.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public async ValueTask<BaseEventState?> ProjectAsync(
            WotNotification notification, CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> completion = await BeginProjectionAsync(cancellationToken).ConfigureAwait(false);
            PreparedOccurrence? prepared = null;
            bool committed = false;
            try
            {
                lock (m_gate)
                {
                    EnsureAvailableCore();
                    prepared = PrepareOccurrence(notification);
                }
                if (prepared is null)
                {
                    return null;
                }
                ConditionState? condition = IsCondition
                    ? await GetConditionAsync(prepared.Occurrence.ConditionId, cancellationToken).ConfigureAwait(false)
                    : Condition;
                lock (m_gate)
                {
                    EnsureAvailableCore();
                    cancellationToken.ThrowIfCancellationRequested();
                    prepared.Captured?.Source.Validate();
                    WotProjectedEventState result = CommitOccurrence(prepared, condition);
                    committed = true;
                    return result;
                }
            }
            finally
            {
                lock (m_gate)
                {
                    if (!committed && prepared is not null)
                    {
                        if (!prepared.IsRetainedRefresh)
                        {
                            prepared.IdentityReservation?.Dispose();
                        }
                        if (prepared.OwnsTransparentReservation)
                        {
                            m_routeRegistry.ReleaseTransparentEvent(this, prepared.Occurrence.EventId);
                        }
                    }
                    m_pendingProjection = null;
                }
                completion.TrySetResult(true);
            }
        }

        /// <summary>
        /// Resolves a local projected event identifier to its original source event identifier.
        /// </summary>
        /// <param name="localEventId">The local event identifier issued by the projected binding.</param>
        /// <param name="originalEventId">The source event identifier when resolution succeeds.</param>
        public ServiceResult ResolveEventId(ByteString localEventId, out ByteString originalEventId)
        {
            return m_routeRegistry.Resolve(this, localEventId, out originalEventId);
        }

        /// <summary>
        /// Registers a captured condition action under an action name.
        /// </summary>
        /// <param name="action">The action name.</param>
        /// <param name="captured">The WoT captured condition action.</param>
        public void RegisterAction(string action, WotCapturedConditionAction captured)
        {
            m_actions.Add(action, captured);
        }

        /// <summary>
        /// Tries to get the captured condition action registered under an action name.
        /// </summary>
        /// <param name="action">The action name.</param>
        /// <param name="captured">The WoT captured condition action.</param>
        public bool TryGetAction(string action, out WotCapturedConditionAction? captured)
        {
            lock (m_gate)
            {
                if (!m_disposed)
                {
                    return m_actions.TryGetValue(action, out captured);
                }
            }
            captured = null;
            return false;
        }

        /// <summary>
        /// Resolves a captured condition action for an event identifier and action name.
        /// </summary>
        /// <param name="eventId">The event ID.</param>
        /// <param name="action">The action name.</param>
        /// <param name="occurrence">The WoT captured event.</param>
        /// <param name="capturedAction">The captured action.</param>
        /// <param name="call">
        /// The call on the generation that owns the action, when resolution succeeds. The caller disposes it after
        /// the invocation; until then that generation keeps the action's source binding open.
        /// </param>
        public ServiceResult ResolveAction(
            ByteString eventId,
            string action,
            out WotCapturedEvent? occurrence,
            out WotCapturedConditionAction? capturedAction,
            out IDisposable? call)
        {
            return m_routeRegistry.ResolveAction(this, eventId, action, out occurrence, out capturedAction, out call);
        }

        /// <summary>
        /// Resolves a captured condition action when the event identifier is owned by this binding.
        /// </summary>
        /// <param name="eventId">The event ID.</param>
        /// <param name="action">The action name.</param>
        /// <param name="occurrence">The WoT captured event.</param>
        /// <param name="capturedAction">The captured action.</param>
        /// <param name="call">
        /// The call on this binding when resolution succeeds; <see cref="WhenActionCallsCompletedAsync"/> waits for
        /// it to be disposed.
        /// </param>
        public bool TryResolveOwnAction(
            ByteString eventId,
            string action,
            out WotCapturedEvent? occurrence,
            out WotCapturedConditionAction? capturedAction,
            out IDisposable? call)
        {
            lock (m_gate)
            {
                if (!m_disposed &&
                    !m_rejectedEvents.Contains(eventId) &&
                    m_origins.TryGetValue(eventId, out Origin? origin) &&
                    origin.Captured is { HasConditionId: true } source &&
                    source.ConditionId == SourceCondition &&
                    m_actions.TryGetValue(action, out capturedAction))
                {
                    m_actionCalls++;
                    occurrence = source;
                    call = new ActionCall(this);
                    return true;
                }
            }
            occurrence = null;
            capturedAction = null;
            call = null;
            return false;
        }

        /// <summary>
        /// Waits until every action call resolved on this binding is disposed. After <see cref="Clear"/> no further
        /// call resolves, so the owning generation may then release the source bindings those calls invoke through.
        /// </summary>
        public Task WhenActionCallsCompletedAsync()
        {
            lock (m_gate)
            {
                if (m_actionCalls == 0)
                {
                    return Task.CompletedTask;
                }
                m_actionCallsCompleted ??= new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                return m_actionCallsCompleted.Task;
            }
        }

        private void EndActionCall()
        {
            TaskCompletionSource<bool>? completed = null;
            lock (m_gate)
            {
                if (--m_actionCalls == 0)
                {
                    completed = m_actionCallsCompleted;
                    m_actionCallsCompleted = null;
                }
            }
            completed?.TrySetResult(true);
        }

        /// <summary>
        /// An action call resolved on a binding; disposing it ends the call.
        /// </summary>
        private sealed class ActionCall(WotProjectedEventBinding binding) : IDisposable
        {
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_ended, 1) == 0)
                {
                    binding.EndActionCall();
                }
            }

            private int m_ended;
        }

        /// <summary>
        /// Tries to resolve the original event identifier when the local identifier is owned by this binding.
        /// </summary>
        /// <param name="localEventId">The local event ID.</param>
        /// <param name="originalEventId">The original event ID.</param>
        public bool TryResolveOwnEventId(ByteString localEventId, out ByteString originalEventId)
        {
            lock (m_gate)
            {
                if (!m_disposed &&
                    !m_rejectedEvents.Contains(localEventId) &&
                    m_routes.TryGetValue(localEventId, out Occurrence occurrence) &&
                    (SourceCondition.IsNull || occurrence.ConditionId == SourceCondition))
                {
                    originalEventId = occurrence.EventId;
                    return true;
                }
            }
            originalEventId = default;
            return false;
        }

        /// <summary>
        /// Retires the binding and clears retained event routes, conditions, actions, and identity reservations.
        /// </summary>
        public void Clear()
        {
            lock (m_gate)
            {
                m_disposed = true;
                foreach (Origin origin in m_origins.Values)
                {
                    origin.IdentityReservation?.Dispose();
                }
                m_identityShare?.Dispose();
                m_routes.Clear();
                m_conditions.Clear();
                m_origins.Clear();
                m_sourceEventIds.Clear();
                m_rejectedEvents.Clear();
                m_actions.Clear();
                MarkDescriptorRetired();
            }
        }

        private async ValueTask<TaskCompletionSource<bool>> BeginProjectionAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task pending;
                lock (m_gate)
                {
                    EnsureAvailableCore();
                    if (m_pendingProjection is null)
                    {
                        m_pendingProjection = new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        return m_pendingProjection;
                    }
                    pending = m_pendingProjection.Task;
                }
                await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private void EnsureAvailableCore()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException(nameof(WotProjectedEventBinding));
            }
            if (StatusCode.IsBad(m_failureStatus))
            {
                throw new ServiceResultException(
                    m_failureStatus, "The event binding is unavailable; replace and drain its owning generation.");
            }
        }

        private PreparedOccurrence? PrepareOccurrence(WotNotification notification)
        {
            if (StatusCode.IsBad(notification.Value.StatusCode))
            {
                throw new ServiceResultException(notification.Value.StatusCode);
            }
            WotCapturedEvent? captured = notification.CapturedEvent;
            captured?.Source.Validate();
            if (IdentityMode == WoTEventIdentityModeEnum.TransparentForwarding)
            {
                AdmitTransparentOccurrence(captured);
            }
            ExpandedNodeId sourceCondition = SourceCondition;
            if (captured is { HasConditionId: true })
            {
                sourceCondition = captured.ConditionId;
            }
            else if (IsCondition && captured is not null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdInvalid, "The source did not supply its required Condition identity.");
            }
            else if (m_fields.Contains(field => field.Path.Count == 0) &&
                TryRead(notification, ["ConditionId"], out Variant conditionId))
            {
                sourceCondition = ReadPortableNodeId(conditionId, notification.NamespaceUris);
            }
            else if (IsCondition && !CanIdentifyConditionWithoutField())
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    "A broad event notifier requires a selected ConditionId to route Condition actions.");
            }
            if (IsCondition)
            {
                if (sourceCondition.IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeIdInvalid,
                        "A Condition notification requires its source Condition identity.");
                }
                if (m_createCondition is null &&
                    Condition is not null &&
                    !SourceCondition.IsNull &&
                    sourceCondition != SourceCondition)
                {
                    return null;
                }
            }
            ByteString originalEventId = default;
            if (captured is { HasEventId: true })
            {
                originalEventId = captured.EventId;
                if (originalEventId.IsEmpty)
                {
                    throw new ServiceResultException(StatusCodes.BadEventIdUnknown);
                }
            }
            else if (m_eventIdMemberPath.Count != 0 &&
                TryRead(notification, m_eventIdMemberPath, out Variant eventId))
            {
                if (!eventId.TryGetValue(out originalEventId) || originalEventId.IsEmpty)
                {
                    throw new ServiceResultException(StatusCodes.BadEventIdUnknown);
                }
            }
            else if (IsCondition)
            {
                throw new ServiceResultException(StatusCodes.BadEventIdUnknown);
            }
            if (IsCondition && captured is not null && (!captured.HasEventId || !captured.HasBranchId))
            {
                throw new ServiceResultException(
                    StatusCodes.BadEventIdUnknown, "The source did not supply its required occurrence identities.");
            }
            ExpandedNodeId branchId = captured is { HasBranchId: true } ? captured.BranchId :
                m_fields.Contains(field => field.Path.Count == 1 &&
                    field.Path[0] == QualifiedName.From(Ua.BrowseNames.BranchId)) &&
                TryRead(notification, [Ua.BrowseNames.BranchId], out Variant branch)
                    ? ReadPortableNodeId(branch, notification.NamespaceUris) : ExpandedNodeId.Null;
            var occurrence = new Occurrence(originalEventId, sourceCondition, branchId);
            if (!m_nativePublication &&
                captured is null &&
                !originalEventId.IsEmpty &&
                m_sourceEventIds.TryGetValue(originalEventId, out ByteString legacyId) &&
                !m_rejectedEvents.Contains(legacyId) &&
                m_origins[legacyId] is { Captured: null } legacy &&
                legacy.Occurrence == occurrence)
            {
                return null;
            }
            IServiceMessageContext sourceContext = captured?.Source.Context ??
                notification.Context ??
                    new ServiceMessageContext(m_context.Telemetry, m_context.EncodeableFactory)
                    {
                        NamespaceUris = notification.NamespaceUris.IsEmpty
                            ? new NamespaceTable() : new NamespaceTable(notification.NamespaceUris.Span.ToArray())
                    };
            ArrayOf<DataValue> sourceFields = CaptureFields(
                notification, sourceContext, out Dictionary<int, SourceField>? unresolved);
            DateTimeUtc now = m_timeProvider.GetUtcNow().UtcDateTime;
            if (!originalEventId.IsEmpty && m_sourceEventIds.TryGetValue(originalEventId, out ByteString retainedId))
            {
                Origin previous = m_origins[retainedId];
                if (m_rejectedEvents.Contains(retainedId) ||
                    previous.Occurrence != occurrence ||
                    !SameCapturedOccurrence(previous.Captured, captured) ||
                    !SameOccurrenceFields(previous, sourceFields, notification, sourceContext,
                        IsRetainedCondition(captured) ? previous.RefreshableFields : [],
                        out bool propertyChanged))
                {
                    m_rejectedEvents.Add(retainedId);
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityChecksFailed,
                        "The source reused an EventId for a different occurrence or state.");
                }
                if (propertyChanged)
                {
                    return new PreparedOccurrence(occurrence, retainedId, captured, sourceFields, now)
                    {
                        CapturedFields = CapturePrivateFields(captured),
                        Unresolved = unresolved,
                        IsRetainedRefresh = true,
                        IdentityReservation = previous.IdentityReservation
                    };
                }
                m_origins[retainedId] = new Origin(
                    captured, now, previous.Fields, occurrence, previous.IdentityReservation,
                    previous.RefreshableFields, previous.Unresolved);
                UpdateDescriptor(captured);
                return null;
            }
            if (m_origins.Count >= m_maxRoutes)
            {
                throw new ServiceResultException(
                    StatusCodes.BadTooManyOperations,
                    "The generation's occurrence evidence capacity was reached; replace and drain the generation.");
            }
            ByteString localEventId = IdentityMode == WoTEventIdentityModeEnum.TransparentForwarding
                ? captured!.EventId : Uuid.NewUuid().ToByteString();
            var prepared = new PreparedOccurrence(occurrence, localEventId, captured, sourceFields, now)
            {
                CapturedFields = CapturePrivateFields(captured),
                Unresolved = unresolved
            };
            try
            {
                if (m_requireServerIdentityAdmission)
                {
                    if (m_eventManager?.SupportsEventIdentityAdmission != true)
                    {
                        throw new ServiceResultException(StatusCodes.BadNotSupported,
                            "Native event projection requires the host's server-wide event admission pipeline.");
                    }
                    m_identityShare ??= m_eventManager.CreateEventIdentityShare();
                    prepared.IdentityReservation = m_eventManager.ReserveEventIdentity(localEventId,
                        new ProjectedIdentitySource(
                            captured, IdentityMode == WoTEventIdentityModeEnum.TransparentForwarding),
                        m_identityShare);
                }
                if (IdentityMode == WoTEventIdentityModeEnum.TransparentForwarding)
                {
                    prepared.OwnsTransparentReservation = m_routeRegistry.AdmitTransparentEvent(this, captured!);
                }
                return prepared;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                prepared.IdentityReservation?.Dispose();
                throw;
            }
        }

        private WotProjectedEventState CommitOccurrence(PreparedOccurrence prepared, ConditionState? condition)
        {
            Occurrence occurrence = prepared.Occurrence;
            var result = new WotProjectedEventState
            {
                NodeId = condition is null ? NodeId.Null : condition.NodeId,
                TypeDefinitionId = EventTypeId
            };
            ConditionState? stagedCondition = condition is not null && occurrence.BranchId.IsNull
                ? (ConditionState)condition.Clone() : null;
            List<PreparedField> fields = prepared.CapturedFields.ToList();
            for (int index = 0; index < m_fields.Count; index++)
            {
                Field field = m_fields[index];
                DataValue value = prepared.Fields[index];
                if (field.Path.Count == 0 || HasCapturedField(prepared.Captured, field.Path))
                {
                    continue;
                }
                fields.Add(new PreparedField(field.Path, value));
            }
            foreach (PreparedField field in fields)
            {
                PopulateField(result, stagedCondition, field.Path, field.Value, occurrence.BranchId);
            }
            SetIdentity(result, prepared.LocalEventId, prepared.ReceiveTime);
            prepared.IdentityReservation?.Attach(m_context, result);
            if (stagedCondition is not null && condition is not null)
            {
                SetIdentity(stagedCondition, prepared.LocalEventId, prepared.ReceiveTime);
                prepared.IdentityReservation?.Attach(m_context, stagedCondition);
                foreach (PreparedField field in fields)
                {
                    SetField(condition, field.Path, field.Value.WrappedValue,
                        field.Value.StatusCode, field.Value.SourceTimestamp);
                }
                SetIdentity(condition, prepared.LocalEventId, prepared.ReceiveTime);
                prepared.IdentityReservation?.Attach(m_context, condition);
            }
            if (!prepared.IsRetainedRefresh && !occurrence.EventId.IsEmpty)
            {
                m_routes.Add(prepared.LocalEventId, occurrence);
                m_sourceEventIds.Add(occurrence.EventId, prepared.LocalEventId);
            }
            ArrayOf<bool> refreshableFields = prepared.IsRetainedRefresh
                ? m_origins[prepared.LocalEventId].RefreshableFields
                : CaptureRefreshableFields(condition, prepared.Captured);
            m_origins[prepared.LocalEventId] = new Origin(
                prepared.Captured, prepared.ReceiveTime, prepared.Fields, occurrence,
                prepared.IdentityReservation, refreshableFields, prepared.Unresolved);
            UpdateDescriptor(prepared.Captured);
            return result;
        }

        private async ValueTask<ConditionState> GetConditionAsync(
            ExpandedNodeId sourceCondition, CancellationToken cancellationToken)
        {
            TaskCompletionSource<ConditionState>? pending = null;
            Task<ConditionState> task;
            lock (m_gate)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(WotProjectedEventBinding));
                }
                if (Condition is not null && sourceCondition == SourceCondition)
                {
                    return Condition;
                }
                if (!m_conditions.TryGetValue(sourceCondition, out task!))
                {
                    if (m_createCondition is null)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadNotSupported,
                            "The configured Condition factory cannot create independent source instances.");
                    }
                    int conditionCount = m_conditions.Count + (Condition is null ? 0 : 1);
                    if (conditionCount >= m_maxRoutes)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadTooManyOperations, "The generation's Condition instance bound was reached.");
                    }
                    pending = new TaskCompletionSource<ConditionState>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    task = pending.Task;
                    m_conditions.Add(sourceCondition, task);
                }
            }
            if (pending is not null)
            {
                try
                {
                    NodeId nodeId = IdentityMode == WoTEventIdentityModeEnum.TransparentForwarding
                        ? ExpandedNodeId.ToNodeId(sourceCondition, m_context.NamespaceUris)
                        : new NodeId("Condition-" + Guid.NewGuid().ToString("N"), EventTypeId.NamespaceIndex);
                    ConditionState created = await m_createCondition!(nodeId, cancellationToken).ConfigureAwait(false);
                    if (created.NodeId != nodeId)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadNodeIdInvalid,
                            "The Condition factory changed the admitted instance identity.");
                    }
                    foreach (string action in s_conditionMethods)
                    {
                        if (created.FindChild(m_context, QualifiedName.From(action)) is MethodState method)
                        {
                            method.Executable = false;
                            method.UserExecutable = false;
                        }
                    }
                    lock (m_gate)
                    {
                        if (m_disposed)
                        {
                            throw new ObjectDisposedException(nameof(WotProjectedEventBinding));
                        }
                    }
                    pending.TrySetResult(created);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    lock (m_gate)
                    {
                        if (m_conditions.TryGetValue(sourceCondition, out Task<ConditionState>? current) &&
                            ReferenceEquals(current, pending.Task))
                        {
                            m_conditions.Remove(sourceCondition);
                        }
                    }
                    pending.TrySetException(exception);
                    _ = pending.Task.Exception;
                    throw;
                }
            }
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private bool CanIdentifyConditionWithoutField()
        {
            return !SourceCondition.IsNull &&
                ExpandedNodeId.Parse(Source.Form.Addressing.Target) == SourceCondition;
        }

        private ArrayOf<DataValue> CaptureFields(
            WotNotification notification,
            IServiceMessageContext sourceContext,
            out Dictionary<int, SourceField>? unresolved)
        {
            unresolved = null;
            var result = new DataValue[m_fields.Count];
            for (int index = 0; index < m_fields.Count; index++)
            {
                if (!notification.Data.TryGetValue(m_fields[index].MemberPath, out DataValue value))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError, "The event notification omitted a selected data member.");
                }
                result[index] = MapField(value, sourceContext, out bool resolved);
                if (!resolved)
                {
                    unresolved ??= [];
                    unresolved.Add(index, new SourceField(
                        WotBindingValueMapper.GetPortableText(value.WrappedValue, sourceContext),
                        value.WrappedValue.TypeInfo, value.StatusCode, value.SourceTimestamp));
                }
            }
            return result;
        }

        /// <summary>
        /// Translates a field of a source event. A re-emitted event reports a field that names a
        /// namespace or server that this server does not know as BadNodeIdInvalid. A forwarded
        /// event must keep the facts of its source, so it is rejected.
        /// </summary>
        private DataValue MapField(in DataValue value, IServiceMessageContext sourceContext, out bool resolved)
        {
            resolved = WotBindingValueMapper.TryTranslate(
                value.WrappedValue, sourceContext, m_valueContext, out Variant mapped);
            if (resolved)
            {
                return new DataValue(mapped, value.StatusCode, value.SourceTimestamp, value.ServerTimestamp);
            }
            if (IdentityMode == WoTEventIdentityModeEnum.TransparentForwarding)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdInvalid,
                    "A forwarded event names a namespace or server that this server does not know.");
            }
            return new DataValue(
                Variant.Null, StatusCodes.BadNodeIdInvalid, value.SourceTimestamp, value.ServerTimestamp);
        }

        private bool SameOccurrenceFields(
            Origin origin,
            ArrayOf<DataValue> current,
            WotNotification notification,
            IServiceMessageContext sourceContext,
            ArrayOf<bool> refreshableFields,
            out bool propertyChanged)
        {
            propertyChanged = false;
            ArrayOf<DataValue> previous = origin.Fields;
            if (previous.Count != current.Count)
            {
                return false;
            }
            for (int index = 0; index < previous.Count; index++)
            {
                Field field = m_fields[index];
                if (field.Path.Count == 1 && field.Path[0] == QualifiedName.From(Ua.BrowseNames.ReceiveTime))
                {
                    continue;
                }
                DataValue left = previous[index];
                DataValue right = current[index];
                TypeInfo type = left.WrappedValue.TypeInfo;
                StatusCode status = left.StatusCode;
                DateTimeUtc sourceTimestamp = left.SourceTimestamp;
                bool sameValue;
                if (origin.Unresolved is { } unresolved && unresolved.TryGetValue(index, out SourceField? source))
                {
                    // compare what the source sent: this server can know the namespace meanwhile.
                    _ = notification.Data.TryGetValue(field.MemberPath, out right);
                    (string value, type, status, sourceTimestamp) = source;
                    sameValue = value == WotBindingValueMapper.GetPortableText(right.WrappedValue, sourceContext);
                }
                else
                {
                    sameValue = left.WrappedValue.Equals(right.WrappedValue);
                }
                if (!status.Equals(right.StatusCode, StatusCodeComparison.AllBits) ||
                    sourceTimestamp != right.SourceTimestamp)
                {
                    return false;
                }
                if (!sameValue)
                {
                    if (refreshableFields.Count != m_fields.Count ||
                        !refreshableFields[index] ||
                        type != right.WrappedValue.TypeInfo)
                    {
                        return false;
                    }
                    propertyChanged = true;
                }
            }
            return true;
        }

        private ArrayOf<bool> CaptureRefreshableFields(ConditionState? condition, WotCapturedEvent? captured)
        {
            if (condition is null || !IsRetainedCondition(captured))
            {
                return [];
            }
            NodeId coreType = condition switch
            {
                LimitAlarmState => Ua.ObjectTypeIds.LimitAlarmType,
                AlarmConditionState => Ua.ObjectTypeIds.AlarmConditionType,
                AcknowledgeableConditionState => Ua.ObjectTypeIds.AcknowledgeableConditionType,
                _ => Ua.ObjectTypeIds.ConditionType
            };
            if (!m_context.TypeTable.IsTypeOf(EventTypeId, coreType))
            {
                return [];
            }
            var children = new List<BaseInstanceState>();
            condition.GetChildren(m_context, children);
            var permitted = new bool[m_fields.Count];
            for (int index = 0; index < m_fields.Count; index++)
            {
                Field field = m_fields[index];
                if (field.Path.Count == 1 &&
                    field.Path[0].NamespaceIndex == 0 &&
                    !HasCapturedField(captured, field.Path))
                {
                    permitted[index] = children.Any(child =>
                        child is PropertyState property &&
                        child.BrowseName == field.Path[0] &&
                        IsNonStateCoreProperty(condition, property));
                }
            }
            return permitted;
        }

        private static bool IsNonStateCoreProperty(ConditionState condition, PropertyState property)
        {
            if (condition is AlarmConditionState alarm &&
                (ReferenceEquals(property, alarm.MaxTimeShelved) ||
                    ReferenceEquals(property, alarm.OnDelay) ||
                    ReferenceEquals(property, alarm.OffDelay) ||
                    ReferenceEquals(property, alarm.ReAlarmTime)))
            {
                return true;
            }
            return condition is LimitAlarmState limit &&
                (ReferenceEquals(property, limit.HighHighLimit) ||
                    ReferenceEquals(property, limit.HighLimit) ||
                    ReferenceEquals(property, limit.LowLimit) ||
                    ReferenceEquals(property, limit.LowLowLimit) ||
                    ReferenceEquals(property, limit.BaseHighHighLimit) ||
                    ReferenceEquals(property, limit.BaseHighLimit) ||
                    ReferenceEquals(property, limit.BaseLowLimit) ||
                    ReferenceEquals(property, limit.BaseLowLowLimit) ||
                    ReferenceEquals(property, limit.SeverityHighHigh) ||
                    ReferenceEquals(property, limit.SeverityHigh) ||
                    ReferenceEquals(property, limit.SeverityLow) ||
                    ReferenceEquals(property, limit.SeverityLowLow) ||
                    ReferenceEquals(property, limit.HighHighDeadband) ||
                    ReferenceEquals(property, limit.HighDeadband) ||
                    ReferenceEquals(property, limit.LowDeadband) ||
                    ReferenceEquals(property, limit.LowLowDeadband));
        }

        private static bool IsRetainedCondition(WotCapturedEvent? captured)
        {
            if (captured is not { HasConditionId: true, HasBranchId: true, HasEventType: true, HasTime: true })
            {
                return false;
            }
            for (int index = 0; index < captured.Clauses.Count; index++)
            {
                WotResolvedEventSelectClause clause = captured.Clauses[index];
                if (clause.TypeDefinitionId == WotCapturedEvent.ConditionTypeId &&
                    clause.BrowsePath == Ua.BrowseNames.Retain)
                {
                    return captured.Fields[index].TryGetValue(out bool retained) && retained;
                }
            }
            return false;
        }

        private static bool SameCapturedOccurrence(WotCapturedEvent? previous, WotCapturedEvent? current)
        {
            if (previous is null)
            {
                return current is null;
            }
            if (current is null ||
                !ReferenceEquals(previous.Source, current.Source) ||
                previous.Clauses.Count != current.Clauses.Count)
            {
                return false;
            }
            for (int index = 0; index < previous.Clauses.Count; index++)
            {
                WotResolvedEventSelectClause clause = previous.Clauses[index];
                if (!clause.Equals(current.Clauses[index]) ||
                    (clause.BrowsePath != Ua.BrowseNames.ReceiveTime &&
                        !previous.Fields[index].Equals(current.Fields[index])))
                {
                    return false;
                }
            }
            return true;
        }

        private ArrayOf<PreparedField> CapturePrivateFields(WotCapturedEvent? captured)
        {
            if (captured is null)
            {
                return [];
            }
            var fields = new List<PreparedField>(captured.Clauses.Count);
            for (int index = 0; index < captured.Clauses.Count; index++)
            {
                WotResolvedEventSelectClause clause = captured.Clauses[index];
                if (clause.IsConditionIdSelection || !IsApplicableCapturedClause(clause))
                {
                    continue;
                }
                Variant value = captured.Fields[index];
                if (value.IsNull)
                {
                    if (IdentityMode == WoTEventIdentityModeEnum.LocalReEmission &&
                        clause.TypeDefinitionId == WotEventSelectClauses.BaseEventTypeId &&
                        clause.BrowsePath is
                            Ua.BrowseNames.EventId or Ua.BrowseNames.EventType or Ua.BrowseNames.SourceNode or
                            Ua.BrowseNames.Time or Ua.BrowseNames.ReceiveTime)
                    {
                        continue;
                    }
                    throw new ServiceResultException(
                        StatusCodes.BadNoData, "The source did not supply a required Core event field: " + clause);
                }
                ArrayOf<QualifiedName> path = clause.PathElements.ConvertAll(
                    element => WotBindingValueMapper.ResolveBrowseName(element, m_context.NamespaceUris));
                DataValue field = MapField(
                    new DataValue(value, StatusCodes.Good, captured.Time, captured.ReceiveTime),
                    captured.Source.Context, out _);
                fields.Add(new PreparedField(path, field));
            }
            return fields.ToArrayOf();
        }

        private bool IsApplicableCapturedClause(WotResolvedEventSelectClause clause)
        {
            if (clause.TypeDefinitionId == WotCapturedEvent.ConditionTypeId)
            {
                return IsCondition;
            }
            if (clause.TypeDefinitionId == WotCapturedEvent.AcknowledgeableConditionTypeId)
            {
                return IsCondition &&
                    m_context.TypeTable.IsTypeOf(
                        EventTypeId, Ua.ObjectTypeIds.AcknowledgeableConditionType);
            }
            if (clause.TypeDefinitionId == WotCapturedEvent.AlarmConditionTypeId)
            {
                return IsCondition && m_context.TypeTable.IsTypeOf(EventTypeId, Ua.ObjectTypeIds.AlarmConditionType);
            }
            return true;
        }

        private bool HasCapturedField(WotCapturedEvent? captured, ArrayOf<QualifiedName> path)
        {
            if (captured is null || path.Contains(name => name.NamespaceIndex != 0))
            {
                return false;
            }
            for (int index = 0; index < captured.Clauses.Count; index++)
            {
                WotResolvedEventSelectClause clause = captured.Clauses[index];
                ArrayOf<string> capturedPath = clause.PathElements;
                if (!IsApplicableCapturedClause(clause) ||
                    captured.Fields[index].IsNull ||
                    path.Count != capturedPath.Count)
                {
                    continue;
                }
                int element = 0;
                while (element < path.Count && path[element].Name == capturedPath[element])
                {
                    element++;
                }
                if (element == path.Count)
                {
                    return true;
                }
            }
            return false;
        }

        private void PopulateField(
            WotProjectedEventState result, ConditionState? condition,
            ArrayOf<QualifiedName> path, in DataValue value, ExpandedNodeId branchId)
        {
            Variant mapped = value.WrappedValue;
            StatusCode status = value.StatusCode;
            if (IdentityMode == WoTEventIdentityModeEnum.LocalReEmission &&
                path.Count == 1 &&
                path[0] == QualifiedName.From(Ua.BrowseNames.BranchId))
            {
                mapped = new Variant(branchId.IsNull ? NodeId.Null :
                    new NodeId(result.NodeId + "#Branch:" + branchId, EventTypeId.NamespaceIndex));
                status = StatusCodes.Good;
            }
            SetField(result, path, mapped, status, value.SourceTimestamp);
            var projectedValue = new DataValue(mapped, status, value.SourceTimestamp, value.ServerTimestamp);
            result.AddField(path, projectedValue);
            if (condition is not null && branchId.IsNull)
            {
                SetField(condition, path, mapped, status, value.SourceTimestamp);
            }
        }

        private void AdmitTransparentOccurrence(WotCapturedEvent? captured)
        {
            ValidatePreparedSource();
            if (m_preparedSource is not null && !ReferenceEquals(captured?.Source, m_preparedSource))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "The event did not originate from its prepared source binding.");
            }
            if (captured is null ||
                !captured.Source.IsAuthenticated ||
                !captured.HasEventId ||
                captured.EventId.IsEmpty ||
                !captured.HasEventType ||
                captured.EventType.IsNull ||
                !captured.HasSourceNode ||
                !captured.HasTime ||
                !captured.HasReceiveTime)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "Transparent forwarding requires captured authenticated source identity and time facts.");
            }
            ExpandedNodeId localType = NodeId.ToExpandedNodeId(EventTypeId, m_context.NamespaceUris);
            if (captured.EventType != localType)
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeDefinitionInvalid,
                    "Transparent forwarding cannot replace the source EventType with a local overlay.");
            }
            if (IsCondition && (!captured.HasConditionId || !captured.HasBranchId))
            {
                throw new ServiceResultException(
                    StatusCodes.BadEventIdUnknown,
                    "A transparent Condition requires its captured source Condition and branch identities.");
            }
            m_routeRegistry.ValidateTransparentSource(this, captured);
        }

        private static bool TryRead(
            WotNotification notification, ArrayOf<string> memberPath, out Variant value)
        {
            if (notification.Data.TryGetValue(memberPath, out DataValue field))
            {
                if (StatusCode.IsBad(field.StatusCode))
                {
                    throw new ServiceResultException(field.StatusCode);
                }
                value = field.WrappedValue;
                return true;
            }
            value = Variant.Null;
            return false;
        }

        private void SetIdentity(BaseEventState state, ByteString eventId, DateTimeUtc now)
        {
            state.EventId ??= PropertyState<ByteString>.With<VariantBuilder>(state);
            // a value of this server replaces that of the device, together with its status.
            state.EventId.Value = eventId;
            state.EventId.StatusCode = StatusCodes.Good;
            state.EventType ??= PropertyState<NodeId>.With<VariantBuilder>(state);
            state.EventType.Value = EventTypeId;
            state.EventType.StatusCode = StatusCodes.Good;
            state.SourceNode ??= PropertyState<NodeId>.With<VariantBuilder>(state);
            if (IdentityMode == WoTEventIdentityModeEnum.LocalReEmission)
            {
                state.SourceNode.Value = Notifier.NodeId;
                state.SourceNode.StatusCode = StatusCodes.Good;
            }
            state.SourceName ??= PropertyState<string>.With<VariantBuilder>(
                state, Notifier.BrowseName.Name ?? string.Empty);
            state.Time ??= PropertyState<DateTimeUtc>.With<VariantBuilder>(state, now);
            state.ReceiveTime ??= PropertyState<DateTimeUtc>.With<VariantBuilder>(state, now);
            if (m_nativePublication)
            {
                state.ReceiveTime.Value = now;
                state.ReceiveTime.StatusCode = StatusCodes.Good;
            }
            state.Message ??= PropertyState<LocalizedText>.With<VariantBuilder>(
                state, new LocalizedText(string.Empty));
            state.Severity ??= PropertyState<ushort>.With<VariantBuilder>(state, (ushort)EventSeverity.Medium);
        }

        private void SetField(
            NodeState state, ArrayOf<QualifiedName> path, Variant value, StatusCode status, DateTimeUtc timestamp)
        {
            NodeState parent = state;
            for (int i = 0; i < path.Count; i++)
            {
                var children = new List<BaseInstanceState>();
                parent.GetChildren(m_context, children);
                BaseInstanceState? child = children.FirstOrDefault(candidate => candidate.BrowseName == path[i]);
                if (child is null && path[i].NamespaceIndex == 0)
                {
                    child = parent.CreateChild(m_context, path[i], assignInstanceNodeIds: false);
                }
                if (child is null)
                {
                    child = new BaseDataVariableState(parent)
                    {
                        BrowseName = path[i],
                        DisplayName = new LocalizedText(path[i].Name),
                        DataType = Ua.DataTypeIds.BaseDataType,
                        ValueRank = ValueRanks.Any
                    };
                    parent.AddChild(child);
                }
                if (i == path.Count - 1)
                {
                    if (child is not BaseVariableState variable)
                    {
                        throw new ServiceResultException(StatusCodes.BadTypeMismatch);
                    }
                    variable.Value = value;
                    variable.StatusCode = status;
                    variable.Timestamp = timestamp;
                }
                parent = child;
            }
        }

        /// <summary>
        /// Converts a captured node identifier to a namespace-portable identifier, rejecting remote server references.
        /// </summary>
        /// <param name="value">The captured source node identifier to make namespace-portable.</param>
        /// <param name="namespaces">The captured namespace table used to interpret node identifiers.</param>
        internal static ExpandedNodeId ReadPortableNodeId(Variant value, ArrayOf<string> namespaces)
        {
            if (value.IsNull)
            {
                return ExpandedNodeId.Null;
            }
            if (value.TryGetValue(out ExpandedNodeId expanded))
            {
                if (expanded.ServerIndex != 0)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeIdInvalid, "A Condition must belong to the selected source server.");
                }
                if (expanded.IsAbsolute || expanded.NamespaceIndex == 0)
                {
                    return expanded;
                }
                var local = ExpandedNodeId.ToNodeId(expanded, new NamespaceTable(namespaces.Span.ToArray()));
                value = new Variant(local);
            }
            if (!value.TryGetValue(out NodeId nodeId))
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid);
            }
            if (nodeId.NamespaceIndex == 0)
            {
                return nodeId;
            }
            if (nodeId.NamespaceIndex >= namespaces.Count)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdInvalid, "A Condition identity has no source namespace mapping.");
            }
            return new ExpandedNodeId(nodeId, namespaces[nodeId.NamespaceIndex]);
        }

        private readonly record struct Field(ArrayOf<string> MemberPath, ArrayOf<QualifiedName> Path);

        private readonly record struct PreparedField(ArrayOf<QualifiedName> Path, DataValue Value);

        private readonly record struct Occurrence(
            ByteString EventId, ExpandedNodeId ConditionId, ExpandedNodeId BranchId);

        private sealed record PreparedOccurrence(
            Occurrence Occurrence,
            ByteString LocalEventId,
            WotCapturedEvent? Captured,
            ArrayOf<DataValue> Fields,
            DateTimeUtc ReceiveTime)
        {
            /// <summary>
            /// Gets or sets the captured fields for <c>PreparedOccurrence</c>.
            /// </summary>
            public ArrayOf<PreparedField> CapturedFields { get; init; }

            /// <summary>
            /// Gets the fields that this server could not translate, as the source sent them.
            /// </summary>
            public IReadOnlyDictionary<int, SourceField>? Unresolved { get; init; }

            /// <summary>
            /// Gets or sets the is retained refresh for <c>PreparedOccurrence</c>.
            /// </summary>
            public bool IsRetainedRefresh { get; init; }

            /// <summary>
            /// Gets or sets the owns transparent reservation for <c>PreparedOccurrence</c>.
            /// </summary>
            public bool OwnsTransparentReservation { get; set; }

            /// <summary>
            /// Gets or sets the identity reservation for <c>PreparedOccurrence</c>.
            /// </summary>
            public EventManager.EventIdentityReservation? IdentityReservation { get; set; }
        }

        private sealed class ProjectedIdentitySource(WotCapturedEvent? captured, bool transparent)
            : IEventIdentitySource
        {
            private WotCapturedEvent? Captured { get; } = captured;

            private bool Transparent { get; } = transparent;

            /// <summary>
            /// Determines whether another identity source refers to the same captured occurrence.
            /// </summary>
            /// <param name="other">The event identity source.</param>
            public bool IsSameOccurrence(IEventIdentitySource other)
            {
                return ReferenceEquals(this, other) ||
                    (Transparent &&
                        Captured is not null &&
                        other is ProjectedIdentitySource { Transparent: true } projected &&
                        ReferenceEquals(Captured, projected.Captured));
            }
        }

        private readonly ISystemContext m_context;
        private readonly int m_maxRoutes;
        private readonly TimeProvider m_timeProvider;
        private readonly WotProjectedEventRouteRegistry m_routeRegistry;
        private readonly IServiceMessageContext m_valueContext;
        private readonly ArrayOf<Field> m_fields;
        private readonly ArrayOf<string> m_eventIdMemberPath;
        private readonly Func<NodeId, CancellationToken, ValueTask<ConditionState>>? m_createCondition;
        private readonly bool m_nativePublication;
        private readonly EventManager? m_eventManager;
        private readonly bool m_requireServerIdentityAdmission;
        private readonly Lock m_gate = new();
        private readonly Dictionary<ExpandedNodeId, Task<ConditionState>> m_conditions = [];
        private readonly Dictionary<ByteString, Occurrence> m_routes = [];
        private readonly Dictionary<ByteString, ByteString> m_sourceEventIds = [];
        private readonly HashSet<ByteString> m_rejectedEvents = [];
        private readonly Dictionary<string, WotCapturedConditionAction> m_actions = [];
        private EventManager.EventIdentityShare? m_identityShare;
        private TaskCompletionSource<bool>? m_pendingProjection;
        private TaskCompletionSource<bool>? m_actionCallsCompleted;
        private int m_actionCalls;
        private bool m_disposed;

        private static readonly ArrayOf<string> s_conditionMethods =
            ["Enable", "Disable", "AddComment", "Acknowledge", "Confirm"];
    }
}
