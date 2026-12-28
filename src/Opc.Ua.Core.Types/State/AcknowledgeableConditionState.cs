// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    public partial class AcknowledgeableConditionState
    {
        /// <summary>
        /// Called after a node is created.
        /// </summary>
        protected override void OnAfterCreate(ISystemContext context, NodeState node, CancellationToken ct = default)
        {
            base.OnAfterCreate(context, node, ct);

            BindDefault(Acknowledge, method => method.OnCall = (c, m, objectId, eventId, comment) =>
                new ValueTask<AddCommentMethodStateResult>(
                    OnAcknowledgeCalled(c.SystemContext, m, objectId, eventId, comment)));

            BindDefault(Confirm, method => method.OnCall = (c, m, objectId, eventId, comment) =>
                new ValueTask<AddCommentMethodStateResult>(
                    OnConfirmCalled(c.SystemContext, m, objectId, eventId, comment)));
        }

        /// <summary>
        /// Sets the acknowledged state of the condition.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="acknowledged">if set to <c>true</c> the condition is acknowledged.</param>
        public virtual void SetAcknowledgedState(ISystemContext context, bool acknowledged)
        {
            SetAcknowledgedState(context, acknowledged, clearChangeMasks: true, updateRetainState: true);
        }

        /// <summary>
        /// Sets the acknowledged state and awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="acknowledged">Whether the condition is acknowledged.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// Derived classes that customize <see cref="SetAcknowledgedState(ISystemContext, bool)"/> must also
        /// override this method.
        /// </remarks>
        public virtual ValueTask SetAcknowledgedStateAsync(
            ISystemContext context,
            bool acknowledged,
            CancellationToken cancellationToken = default)
        {
            return SetAcknowledgedStateAsync(
                context, acknowledged, clearChangeMasks: true, updateRetainState: true, cancellationToken);
        }

        /// <summary>
        /// Sets acknowledgement attributes and optionally awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="acknowledged">Whether the condition is acknowledged.</param>
        /// <param name="clearChangeMasks">Whether to notify state observers now.</param>
        /// <param name="updateRetainState">Whether to derive the Retain state.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        public virtual async ValueTask SetAcknowledgedStateAsync(
            ISystemContext context,
            bool acknowledged,
            bool clearChangeMasks,
            bool updateRetainState,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (acknowledged)
            {
                UpdateStateAfterAcknowledge(context);
                m_acknowledgeCount++;
            }
            else
            {
                BeginOccurrenceIfAcknowledged();
                UpdateStateAfterUnacknowledge(context);
            }

            AckedState!.Timestamp = DateTimeUtc.Now;
            if (updateRetainState)
            {
                UpdateRetainState();
            }
            if (clearChangeMasks)
            {
                await ClearChangeMasksAsync(context, includeChildren: true, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Sets acknowledgement attributes and optionally publishes their change masks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="acknowledged">Whether the condition is acknowledged.</param>
        /// <param name="clearChangeMasks">
        /// Whether to notify state observers now. Otherwise the caller clears change masks after its other updates.
        /// </param>
        /// <param name="updateRetainState">
        /// Whether to derive Retain, including invoking a configured retain-state provider.
        /// Otherwise the caller assigns Retain after its other updates.
        /// </param>
        public void SetAcknowledgedState(
            ISystemContext context, bool acknowledged, bool clearChangeMasks, bool updateRetainState)
        {
            if (acknowledged)
            {
                UpdateStateAfterAcknowledge(context);
                m_acknowledgeCount++;
            }
            else
            {
                BeginOccurrenceIfAcknowledged();
                UpdateStateAfterUnacknowledge(context);
            }

            AckedState!.Timestamp = DateTimeUtc.Now; // ConditionState.Initialize creates AckedState
            if (updateRetainState)
            {
                UpdateRetainState();
            }
            if (clearChangeMasks)
            {
                ClearChangeMasks(context, includeChildren: true);
            }
        }

        /// <summary>
        /// Sets the confirmed state of the condition.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="confirmed">if set to <c>true</c> the condition is confirmed.</param>
        public virtual void SetConfirmedState(ISystemContext context, bool confirmed)
        {
            if (confirmed)
            {
                UpdateStateAfterConfirm(context);
                m_confirmCount++;
            }
            else
            {
                UpdateStateAfterUnconfirm(context);
            }

            ConfirmedState?.Timestamp = DateTimeUtc.Now;

            UpdateRetainState();
            ClearChangeMasks(context, includeChildren: true);
        }

        /// <summary>
        /// Sets the confirmed state and awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="confirmed">Whether the condition is confirmed.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// Derived classes that customize <see cref="SetConfirmedState"/> must also override this method.
        /// </remarks>
        public virtual async ValueTask SetConfirmedStateAsync(
            ISystemContext context,
            bool confirmed,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (confirmed)
            {
                UpdateStateAfterConfirm(context);
                m_confirmCount++;
            }
            else
            {
                UpdateStateAfterUnconfirm(context);
            }

            ConfirmedState?.Timestamp = DateTimeUtc.Now;
            UpdateRetainState();
            await ClearChangeMasksAsync(context, includeChildren: true, CancellationToken.None)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Records committed acknowledgement and confirmation transitions without changing their field values.
        /// </summary>
        internal void RecordReplicatedMethodTransitions(bool wasAcknowledged, bool wasConfirmed)
        {
            if (!wasAcknowledged && AckedState?.Id?.Value == true)
            {
                m_acknowledgeCount++;
            }
            if (!wasConfirmed && ConfirmedState?.Id?.Value == true)
            {
                m_confirmCount++;
            }
        }

        /// <summary>
        /// Raised when a condition is acknowledged.
        /// </summary>
        /// <remarks>
        /// Return code can be used to cancel the operation.
        /// </remarks>
        public ConditionAddCommentEventHandler OnAcknowledge;

        /// <summary>
        /// Raised when a condition is confirmed.
        /// </summary>
        /// <remarks>
        /// Return code can be used to cancel the operation.
        /// </remarks>
        public ConditionAddCommentEventHandler OnConfirm;

        /// <summary>
        /// Updates the effective state for the condition.
        /// </summary>
        /// <param name="context">The context.</param>
        protected override void UpdateEffectiveState(ISystemContext context)
        {
            if (!EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                base.UpdateEffectiveState(context);
                return;
            }

            if (SupportsConfirm() && !ConfirmedState!.Id!.Value) // SupportsConfirm() implies ConfirmedState/Id non-null
            {
                SetEffectiveSubState(context, ConfirmedState.Value, DateTime.MinValue);
                return;
            }

            if (AckedState != null)
            {
                SetEffectiveSubState(context, AckedState.Value, DateTime.MinValue);
            }
        }

        /// <summary>
        /// Called when the Acknowledge method is called.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="method">The method being called.</param>
        /// <param name="objectId">The id of the object.</param>
        /// <param name="eventId">The identifier for the event which is the target for the comment.</param>
        /// <param name="comment">The comment.</param>
        /// <returns>Any error.</returns>
        protected virtual ServiceResult OnAcknowledgeCalled(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ByteString eventId,
            LocalizedText comment)
        {
            // before OnAcknowledge, which may report a new event of the condition.
            AcknowledgeableConditionState? branch = GetAcknowledgeableBranch(eventId);
            ServiceResult error = ProcessBeforeAcknowledge(context, eventId, comment);

            if (ServiceResult.IsGood(error))
            {
                if (branch != null)
                {
                    error = branch.OnAcknowledgeCalled(context, method, objectId, eventId, comment);

                    if (ServiceResult.IsGood(error))
                    {
                        if (SupportsConfirm())
                        {
                            RekeyBranch(branch);
                        }
                        else
                        {
                            RemoveBranch(branch);
                        }
                    }
                }
                else
                {
                    SetAcknowledgedState(context, true);

                    if (SupportsConfirm())
                    {
                        SetConfirmedState(context, false);
                    }
                    RecordMethodTarget(eventId);
                }
            }

            if (ServiceResult.IsGood(error))
            {
                // If this is a branch, the comment goes to both the branch and the original event
                if (CanSetComment(comment))
                {
                    SetComment(context, NormalizeMethodComment(comment), GetCurrentUserId(context) ?? string.Empty);
                }

                UpdateRetainState();
            }

            if (EventsMonitored())
            {
                // report a state change event.
                if (ServiceResult.IsGood(error))
                {
                    ReportStateChange(context, false);
                }

                // raise the audit event.
                var e = new AuditConditionAcknowledgeEventState(null);

                var info = new TranslationInfo(
                    "AuditConditionAcknowledge",
                    "en-US",
                    "The Acknowledge method was called.");

                e.Initialize(
                    context,
                    this,
                    EventSeverity.Low,
                    new LocalizedText(info),
                    ServiceResult.IsGood(error),
                    DateTime.UtcNow);

                e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                e.SetChildValue(context, BrowseNames.SourceName, "Method/Acknowledge", false);

                e.SetChildValue(context, BrowseNames.MethodId, method.NodeId, false);
                e.SetChildValue(
                    context,
                    BrowseNames.InputArguments,
                    Variant.From(new Variant[] { eventId, comment }),
                    false);

                e.SetChildValue(context, BrowseNames.ConditionEventId, eventId, false);
                e.SetChildValue(context, BrowseNames.Comment, comment, false);

                ReportEvent(context, e);
            }

            return error;
        }

        /// <summary>
        /// Does any processing before adding a comment to a condition.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="eventId">The identifier for the event which is the target for the comment.</param>
        /// <param name="comment">The comment.</param>
        protected virtual ServiceResult ProcessBeforeAcknowledge(
            ISystemContext context,
            ByteString eventId,
            LocalizedText comment)
        {
            if (eventId.IsEmpty)
            {
                return StatusCodes.BadEventIdUnknown;
            }

            if (!EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                return StatusCodes.BadConditionDisabled;
            }

            // Part 9 5.7.3: the EventId identifies a state the condition or one of its branches
            // reported (possibly superseded by a later state change), and only a state that
            // was not acknowledged yet can be acknowledged.
            if (ResolveEventId(eventId) is not { Owner: AcknowledgeableConditionState target } reported)
            {
                return StatusCodes.BadEventIdUnknown;
            }

            if (target.AckedState?.Id?.Value == true || reported.AcknowledgedSince)
            {
                return StatusCodes.BadConditionBranchAlreadyAcked;
            }

            if (!reported.IsLive)
            {
                // the branch that reported the EventId no longer exists.
                return StatusCodes.BadEventIdUnknown;
            }

            if (OnAcknowledge != null)
            {
                try
                {
                    return OnAcknowledge(context, this, eventId, comment);
                }
                catch (Exception e)
                {
                    return ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Unexpected error acknowledging a Condition.");
                }
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Updates the condition state after enabling.
        /// </summary>
        /// <param name="context">The system context.</param>
        protected virtual void UpdateStateAfterAcknowledge(ISystemContext context)
        {
            var state = new TranslationInfo(
                "ConditionStateAcknowledged",
                "en-US",
                ConditionStateNames.Acknowledged);

            TwoStateVariableState ackedState = AckedState!; // ConditionState.Initialize creates AckedState
            ackedState.Value = new LocalizedText(state);
            ackedState.Id!.Value = true;

            ackedState.TransitionTime?.Value = DateTimeUtc.Now;

            UpdateEffectiveState(context);
        }

        /// <summary>
        /// Updates the condition state after disabling.
        /// </summary>
        /// <param name="context">The system context.</param>
        protected virtual void UpdateStateAfterUnacknowledge(ISystemContext context)
        {
            var state = new TranslationInfo(
                "ConditionStateUnacknowledged",
                "en-US",
                ConditionStateNames.Unacknowledged);

            TwoStateVariableState ackedState = AckedState!; // ConditionState.Initialize creates AckedState
            ackedState.Value = new LocalizedText(state);
            ackedState.Id!.Value = false;

            ackedState.TransitionTime?.Value = DateTimeUtc.Now;

            UpdateEffectiveState(context);
        }

        /// <summary>
        /// Called when the Confirm method is called.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="method">The method being called.</param>
        /// <param name="objectId">The id of the object.</param>
        /// <param name="eventId">The identifier for the event which is the target for the comment.</param>
        /// <param name="comment">The comment.</param>
        /// <returns>Any error.</returns>
        protected virtual ServiceResult OnConfirmCalled(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ByteString eventId,
            LocalizedText comment)
        {
            // before OnConfirm, which may report a new event of the condition.
            AcknowledgeableConditionState? branch = GetAcknowledgeableBranch(eventId);
            ServiceResult error = ProcessBeforeConfirm(context, eventId, comment);

            if (ServiceResult.IsGood(error))
            {
                if (branch != null)
                {
                    error = branch.OnConfirmCalled(context, method, objectId, eventId, comment);

                    if (ServiceResult.IsGood(error))
                    {
                        RemoveBranch(branch);
                    }
                }
                else
                {
                    SetConfirmedState(context, true);
                    RecordMethodTarget(eventId);
                }
            }

            if (ServiceResult.IsGood(error))
            {
                // If this is a branch, the comment goes to both the branch and the original event
                if (CanSetComment(comment))
                {
                    SetComment(context, NormalizeMethodComment(comment), GetCurrentUserId(context) ?? string.Empty);
                }

                UpdateRetainState();
            }

            if (EventsMonitored())
            {
                // report a state change event.
                if (ServiceResult.IsGood(error))
                {
                    ReportStateChange(context, false);
                }

                // raise the audit event.
                var e = new AuditConditionConfirmEventState(null);

                var info = new TranslationInfo(
                    "AuditConditionConfirm",
                    "en-US",
                    "The Confirm method was called.");

                e.Initialize(
                    context,
                    this,
                    EventSeverity.Low,
                    new LocalizedText(info),
                    ServiceResult.IsGood(error),
                    DateTime.UtcNow);

                e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                e.SetChildValue(context, BrowseNames.SourceName, "Method/Confirm", false);

                e.SetChildValue(context, BrowseNames.MethodId, method.NodeId, false);
                e.SetChildValue(
                    context,
                    BrowseNames.InputArguments,
                    Variant.From(new Variant[] { eventId, comment }),
                    false);

                e.SetChildValue(context, BrowseNames.ConditionEventId, eventId, false);
                e.SetChildValue(context, BrowseNames.Comment, comment, false);

                ReportEvent(context, e);
            }

            return error;
        }

        /// <summary>
        /// Does any processing before adding a comment to a condition.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="eventId">The identifier for the event which is the target for the comment.</param>
        /// <param name="comment">The comment.</param>
        protected virtual ServiceResult ProcessBeforeConfirm(
            ISystemContext context,
            ByteString eventId,
            LocalizedText comment)
        {
            if (eventId.IsEmpty)
            {
                return StatusCodes.BadEventIdUnknown;
            }

            if (!EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                return StatusCodes.BadConditionDisabled;
            }

            // Part 9 5.7.4: the EventId identifies a state the condition or one of its branches
            // reported (possibly superseded by a later state change), and only a state that
            // was not confirmed yet can be confirmed.
            if (ResolveEventId(eventId) is not { Owner: AcknowledgeableConditionState target } reported)
            {
                return StatusCodes.BadEventIdUnknown;
            }

            if (target.ConfirmedState?.Id?.Value == true || reported.ConfirmedSince)
            {
                return StatusCodes.BadConditionBranchAlreadyConfirmed;
            }

            if (!reported.IsLive)
            {
                // the branch that reported the EventId no longer exists.
                return StatusCodes.BadEventIdUnknown;
            }

            if (OnConfirm != null)
            {
                try
                {
                    return OnConfirm(context, this, eventId, comment);
                }
                catch (Exception e)
                {
                    return ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Unexpected error confirming a Condition.");
                }
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Updates the condition state after enabling.
        /// </summary>
        /// <param name="context">The system context.</param>
        protected virtual void UpdateStateAfterConfirm(ISystemContext context)
        {
            if (ConfirmedState is { } confirmedState)
            {
                var state = new TranslationInfo(
                    "ConditionStateConfirmed",
                    "en-US",
                    ConditionStateNames.Confirmed);

                confirmedState.Value = new LocalizedText(state);
                confirmedState.Id!.Value = true; // Id is created with ConfirmedState

                confirmedState.TransitionTime?.Value = DateTimeUtc.Now;

                UpdateEffectiveState(context);
            }
        }

        /// <summary>
        /// Updates the condition state after disabling.
        /// </summary>
        /// <param name="context">The system context.</param>
        protected virtual void UpdateStateAfterUnconfirm(ISystemContext context)
        {
            if (ConfirmedState is { } confirmedState)
            {
                var state = new TranslationInfo(
                    "ConditionStateUnconfirmed",
                    "en-US",
                    ConditionStateNames.Unconfirmed);

                confirmedState.Value = new LocalizedText(state);
                confirmedState.Id!.Value = false; // Id is created with ConfirmedState

                confirmedState.TransitionTime?.Value = DateTimeUtc.Now;

                UpdateEffectiveState(context);
            }
        }

        /// <summary>
        /// Determines if a comment should be added on Acknowledgement or Confirm.
        /// </summary>
        /// <param name="comment">The client provided comment.</param>
        /// <returns>Boolean stating whether the comment should be set</returns>
        /// <remarks>
        /// According to the specification for Alarms, the Acknowledgement states that
        /// "If the comment field is NULL (both locale and text are empty) it will be
        /// ignored and any existing comments will remain unchanged."
        /// This also applies to the Confirm method, although the spec needs updating
        /// (Mantis issue 6405)
        /// </remarks>
        private static bool CanSetComment(LocalizedText comment)
        {
            // Per OPC UA Part 9, a Null comment (no translation and empty/absent
            // text) passed to Acknowledge or Confirm must not overwrite the
            // Condition's existing Comment.
            return !comment.IsNullOrEmpty ||
                !string.IsNullOrEmpty(comment.Locale);
        }

        private static LocalizedText NormalizeMethodComment(LocalizedText comment)
        {
            return new LocalizedText(comment.Locale ?? string.Empty, comment.Text ?? string.Empty);
        }

        /// <summary>
        /// Determines if this Event supports Confirm.
        /// </summary>
        /// <returns>
        /// Boolean stating whether the Confirm is supported
        /// </returns>
        public bool SupportsConfirm()
        {
            bool supportsConfirm = false;

            if (ConfirmedState != null &&
                !ConfirmedState.Value.IsNullOrEmpty)
            {
                supportsConfirm = true;
            }

            return supportsConfirm;
        }

        /// <summary>
        /// Starts a new occurrence when an acknowledged condition becomes unacknowledged. A condition that
        /// is still unacknowledged stays in the same occurrence.
        /// </summary>
        private void BeginOccurrenceIfAcknowledged()
        {
            if (AckedState!.Id!.Value) // ConditionState.Initialize creates AckedState/Id
            {
                m_occurrence = new ConditionOccurrence();
            }
        }

        /// <summary>
        /// Determines whether a specified branch exists, and returns it as AcknowledgeableConditionState
        /// </summary>
        /// <param name="eventId">Desired Event Id</param>
        /// <returns>
        /// AcknowledgeableConditionState branch if it exists
        /// </returns>
        private AcknowledgeableConditionState? GetAcknowledgeableBranch(ByteString eventId)
        {
            // the EventId may be a superseded EventId of the branch.
            if ((GetBranch(eventId) ?? ResolveEventId(eventId)?.Owner) is AcknowledgeableConditionState branch &&
                !ReferenceEquals(branch, this))
            {
                return branch;
            }

            return null;
        }

        /// <summary>
        /// Determines the desired Retain state based off of the values of AckedState and
        /// ConfirmedState if ConfirmedState is supported
        /// </summary>
        /// <remarks>
        /// All implementations of this method should check the enabled state
        /// </remarks>
        protected override bool GetRetainState()
        {
            bool retainState = false;

            if (EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                retainState = base.GetRetainState();

                if (!AckedState!.Id!.Value) // ConditionState.Initialize creates AckedState/Id
                {
                    retainState = true;
                }
                else if (SupportsConfirm() && !ConfirmedState!.Id!.Value) // SupportsConfirm() implies ConfirmedState/Id non-null
                {
                    retainState = true;
                }
            }

            return retainState;
        }
    }
}
