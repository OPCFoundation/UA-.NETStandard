// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua
{
#pragma warning disable CA1001 // Using timers that are disposed in OnAfterDelete
    public partial class AlarmConditionState
    {
#pragma warning restore CA1001 // Using timers that are disposed in OnAfterDelete
        /// <summary>
        /// Create alarm condition
        /// </summary>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="parent"></param>
        public AlarmConditionState(ITelemetryContext telemetry, NodeState parent)
            : this(telemetry, parent, null)
        {
        }

        /// <summary>
        /// Create alarm condition with an explicit time provider.
        /// </summary>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="parent">The parent node.</param>
        /// <param name="timeProvider">Time provider used for unshelve scheduling and durations.</param>
        public AlarmConditionState(
            ITelemetryContext telemetry,
            NodeState parent,
            TimeProvider? timeProvider = null)
            : this(parent)
        {
            m_logger = telemetry.CreateLogger<AlarmConditionState>();
            TimeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <inheritdoc/>
        private protected override void BindDefaultMethods(bool created)
        {
            base.BindDefaultMethods(created);

            if (ShelvingState is { } shelvingState)
            {
                if (shelvingState.UnshelveTime is { } unshelveTime &&
                    (created || unshelveTime.ValueSource is StoredValueSource))
                {
                    unshelveTime.ValueSource = VariableValueSource.Callback(
                        (ValueReadHandler)((NodeCallbackContext c, BaseVariableState n, ref Variant v) =>
                            OnReadUnshelveTime(c.SystemContext, n, ref v)),
                        null);
                    unshelveTime.MinimumSamplingInterval = 1000;
                }

                BindDefault(shelvingState.OneShotShelve, method => method.OnCall = BindMethod(OnOneShotShelve)); // OneShotShelve is created with ShelvingState
                BindExecutable(shelvingState.OneShotShelve!, IsOneShotShelveExecutable);

                BindDefault(shelvingState.TimedShelve, method => method.OnCall = (c, m, objectId, shelvingTime) =>
                    new ValueTask<TimedShelveMethodStateResult>(
                        OnTimedShelve(c.SystemContext, m, objectId, shelvingTime))); // TimedShelve is created with ShelvingState
                BindExecutable(shelvingState.TimedShelve!, IsTimedShelveExecutable);

                BindDefault(shelvingState.Unshelve, method => method.OnCall = BindMethod(OnUnshelve)); // Unshelve is created with ShelvingState
                BindExecutable(shelvingState.Unshelve!, IsUnshelveExecutable);
            }

            WireAlarmMethods();

            void BindExecutable(MethodState method, NodeAttributeEventHandler<bool> handler)
            {
                method.OnReadExecutable = created ? handler : method.OnReadExecutable ?? handler;
                method.OnReadUserExecutable = created ? handler : method.OnReadUserExecutable ?? handler;
            }
        }

        /// <inheritdoc/>
        protected override void OnAfterDelete(ISystemContext context)
        {
            base.OnAfterDelete(context);
            StopShelvingTimers();
        }

        /// <summary>
        /// Whether the alarm is shelved, once or for a time.
        /// </summary>
        internal bool IsShelved =>
            ShelvingState?.CurrentState?.Id is { } state &&
            !state.Value.IsNull &&
            state.Value != ObjectIds.ShelvedStateMachineType_Unshelved;

        /// <summary>
        /// Stops the shelving timers of an alarm that is no longer in use. A callback that is already waiting
        /// for its execution does nothing, and one that runs cannot change the shelving anymore.
        /// </summary>
        internal void StopShelvingTimers()
        {
            lock (TransitionLock)
            {
                m_shelving++;
                m_shelveTime = 0;
                m_unshelveTimer?.Dispose();
                m_unshelveTimer = null;
                m_updateUnshelveTimer?.Dispose();
                m_updateUnshelveTimer = null;
            }
        }

        /// <summary>
        /// Shelves the alarm if its current state permits the method, which another call can have changed since
        /// the method looked at it.
        /// </summary>
        /// <returns>Whether this call shelved the alarm.</returns>
        internal bool TryShelve(ISystemContext context, bool oneShot, double shelvingTime)
        {
            using TransitionScope transition = EnterTransition(context);
            if (ShelvingState?.IsCausePermitted(
                context,
                oneShot ? Methods.ShelvedStateMachineType_OneShotShelve : Methods.ShelvedStateMachineType_TimedShelve,
                false) != true)
            {
                return false;
            }
            UpdateShelvingState(context, true, oneShot, shelvingTime);
            NotifyStateChange(context);
            return true;
        }

        /// <summary>
        /// Unshelves the alarm unless it is not shelved anymore.
        /// </summary>
        /// <returns>Whether this call unshelved the alarm.</returns>
        internal bool TryUnshelve(ISystemContext context)
        {
            using TransitionScope transition = EnterTransition(context);
            if (!IsShelved)
            {
                return false;
            }
            UpdateShelvingState(context, false, false, 0);
            NotifyStateChange(context);
            return true;
        }

        /// <summary>
        /// Unshelves the alarm if the time of its current shelving is over and reports that under the
        /// conditions that apply to the Unshelve method. A client can unshelve the alarm or shelve it again just
        /// when the timer runs; that shelving is not the one that ends.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="message">The message of the event.</param>
        internal void EndExpiredShelving(ISystemContext context, LocalizedText message)
        {
            // One transition: the event shows the end of this shelving, also when a client shelves the alarm
            // before it is delivered.
            using TransitionScope transition = EnterTransition(context);
            if (!IsShelved || IsExpiryOutdated() || m_shelveTime <= 0 || GetRemainingShelveTime() >= 1)
            {
                return;
            }
            UpdateShelvingState(context, false, false, 0);
            NotifyStateChange(context);
            // Condition states always have EnabledState and Id after construction.
            if (AutoReportStateChanges && EnabledState!.Id!.Value)
            {
                Message!.Value = message; // ConditionState.Initialize creates Message
                ReportStateChange(context, false);
            }
        }

        /// <summary>
        /// Whether this thread handles the end of a shelving that is not the current one, because a client changed
        /// the shelving since the timer ran or the alarm was deleted. The caller holds the transition lock.
        /// </summary>
        private bool IsExpiryOutdated()
        {
            return t_expiring is { } expiring &&
                ReferenceEquals(expiring.Alarm, this) &&
                expiring.Shelving != m_shelving;
        }

        /// <summary>
        /// Gets the rest of the current shelving time in milliseconds. The caller holds the transition lock.
        /// </summary>
        private double GetRemainingShelveTime()
        {
            return m_shelveTime - m_shelvingClock.GetElapsedTime(m_shelveStartTimestamp).TotalMilliseconds;
        }

        /// <summary>
        /// Defines how often to update the UnshelveTime when Shelving State is TimedShelve or OneShotShelved.
        /// Defaults to 1000 ms
        /// </summary>
        public int UnshelveTimeUpdateRate { get; set; } = 1000;

        /// <summary>
        /// Called when one or more sub-states change state.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="displayName">The display name for the effective state.</param>
        /// <param name="transitionTime">The transition time.</param>
        public virtual void SetActiveEffectiveSubState(
            ISystemContext context,
            LocalizedText displayName,
            DateTime transitionTime)
        {
            TwoStateVariableState activeState = ActiveState!; // alarm conditions always have ActiveState
            activeState.EffectiveDisplayName?.Value = displayName;

            if (activeState.EffectiveTransitionTime is { } effectiveTransitionTime)
            {
                effectiveTransitionTime.Value = transitionTime != DateTime.MinValue
                    ? transitionTime
                    : UtcNow;
            }
        }

        /// <summary>
        /// Gets when the alarm is scheduled to be unshelved.
        /// </summary>
        /// <value>The unshelve time.</value>
        public DateTime UnshelveTime { get; private set; }

        /// <summary>
        /// Sets the active state of the condition.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="active">if set to <c>true</c> the condition is active.</param>
        public virtual void SetActiveState(ISystemContext context, bool active)
        {
            SetActiveState(context, active, clearChangeMasks: true, updateRetainState: true);
        }

        /// <summary>
        /// Sets the active state and awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="active">Whether the condition is active.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// Derived classes that customize <see cref="SetActiveState(ISystemContext, bool)"/> must also override
        /// this method. The latched, silence and shelving states change in the same transition, so this calls the
        /// synchronous <see cref="SetLatchedState(ISystemContext, bool)"/>,
        /// <see cref="SetSilenceState(ISystemContext, bool)"/> and <see cref="SetShelvingState"/>, but not their
        /// asynchronous counterparts: a customization has to override both.
        /// </remarks>
        public virtual ValueTask SetActiveStateAsync(
            ISystemContext context,
            bool active,
            CancellationToken cancellationToken = default)
        {
            return SetActiveStateAsync(
                context, active, clearChangeMasks: true, updateRetainState: true, cancellationToken);
        }

        /// <summary>
        /// Sets active-state attributes and optionally awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="active">Whether the condition is active.</param>
        /// <param name="clearChangeMasks">Whether to notify state observers now.</param>
        /// <param name="updateRetainState">Whether to derive the Retain state.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// Deferred notifications are not supported for one-shot unshelving, which processes a separate
        /// state machine with its own transition callbacks.
        /// Derived classes customizing calls with these options must override this overload.
        /// </remarks>
        public virtual async ValueTask SetActiveStateAsync(
            ISystemContext context,
            bool active,
            bool clearChangeMasks,
            bool updateRetainState,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ChangeAsync(
                context,
                () => UpdateActiveState(context, active, clearChangeMasks, updateRetainState),
                CancellationToken.None,
                clearChangeMasks ? [LatchedState, SilenceState, ShelvingState] : []).ConfigureAwait(false);
        }

        /// <summary>
        /// Sets active-state attributes and optionally publishes their change masks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="active">Whether the condition is active.</param>
        /// <param name="clearChangeMasks">
        /// Whether to notify state observers now. Otherwise the caller clears change masks after its other updates.
        /// </param>
        /// <param name="updateRetainState">
        /// Whether to derive Retain, including invoking a configured retain-state provider.
        /// Otherwise the caller assigns Retain after its other updates.
        /// </param>
        /// <remarks>
        /// Deferred notifications are not supported for one-shot unshelving, which processes a separate
        /// state machine with its own transition callbacks.
        /// Derived classes customizing calls with these options must override this overload.
        /// </remarks>
        public virtual void SetActiveState(
            ISystemContext context, bool active, bool clearChangeMasks, bool updateRetainState)
        {
            using TransitionScope transition = EnterTransition(context);
            UpdateActiveState(context, active, clearChangeMasks, updateRetainState);
        }

        /// <summary>
        /// Sets the active state and the states that depend on it. The caller is in a transition.
        /// </summary>
        private void UpdateActiveState(
            ISystemContext context, bool active, bool clearChangeMasks, bool updateRetainState)
        {
            ValidateActiveStateUpdate(active, clearChangeMasks);
            TranslationInfo state;
            if (active)
            {
                state = new TranslationInfo(
                    "ConditionStateActive",
                    "en-US",
                    ConditionStateNames.Active);

                // When a latched alarm activates, set LatchedState to true
                if (LatchedState != null && !LatchedState.Id!.Value)
                {
                    if (clearChangeMasks)
                    {
                        SetLatchedState(context, true);
                    }
                    else
                    {
                        SetLatchedState(context, true, clearChangeMasks: false);
                    }
                }

                // New activation resets silence state
                if (SilenceState is { } silenceState && silenceState.Id!.Value)
                {
                    if (clearChangeMasks)
                    {
                        SetSilenceState(context, false);
                    }
                    else
                    {
                        SetSilenceState(context, false, clearChangeMasks: false);
                    }
                }
            }
            else
            {
                // update shelving state if one shot mode.
                if (ShelvingState != null && m_oneShot)
                {
                    SetShelvingState(context, false, false, 0);
                }

                state = new TranslationInfo(
                    "ConditionStateInactive",
                    "en-US",
                    ConditionStateNames.Inactive);
            }

            TwoStateVariableState activeState = ActiveState!; // alarm conditions always have ActiveState
            activeState.Value = new LocalizedText(state);
            activeState.Id!.Value = active; // Id is created with ActiveState

            activeState.TransitionTime?.Value = UtcNow;

            activeState.Timestamp = UtcNow;
            UpdateEffectiveState(context);
            if (updateRetainState)
            {
                UpdateRetainState();
            }
            if (clearChangeMasks)
            {
                NotifyStateChange(context);
            }
        }

        /// <summary>
        /// Validates notification options before an active-state update changes any attributes.
        /// </summary>
        /// <param name="active">Whether the condition will be active.</param>
        /// <param name="clearChangeMasks">Whether to notify state observers now.</param>
        protected void ValidateActiveStateUpdate(bool active, bool clearChangeMasks)
        {
            if (!clearChangeMasks && !active && ShelvingState != null && m_oneShot)
            {
                throw new InvalidOperationException("One-shot unshelving cannot defer its transition notifications.");
            }
        }

        /// <summary>
        /// Sets the suppressed state of the condition.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="suppressed">if set to <c>true</c> the condition is suppressed.</param>
        public virtual void SetSuppressedState(ISystemContext context, bool suppressed)
        {
            if (SuppressedState is not { } suppressedState)
            {
                return;
            }
            using TransitionScope transition = EnterTransition(context);

            TranslationInfo state;
            if (suppressed)
            {
                SuppressedOrShelved!.Value = true; // SuppressedOrShelved is created with the alarm

                state = new TranslationInfo(
                    "ConditionStateSuppressed",
                    "en-US",
                    ConditionStateNames.Suppressed);
            }
            else
            {
                if ((ShelvingState == null ||
                    ShelvingState.CurrentState!.Id!.Value == ObjectIds
                        .ShelvedStateMachineType_Unshelved) &&
                    (OutOfServiceState == null || !OutOfServiceState.Id!.Value))  // CurrentState/Id are populated by the state machine ctor
                {
                    SuppressedOrShelved!.Value = false; // SuppressedOrShelved is created with the alarm
                }

                state = new TranslationInfo(
                    "ConditionStateUnsuppressed",
                    "en-US",
                    ConditionStateNames.Unsuppressed);
            }

            suppressedState.Value = new LocalizedText(state);
            suppressedState.Id!.Value = suppressed; // Id is created with SuppressedState

            suppressedState.TransitionTime?.Value = UtcNow;

            suppressedState.Timestamp = UtcNow;
            UpdateEffectiveState(context);
            NotifyStateChange(context);
        }

        /// <summary>
        /// Sets the shelving state of the condition.
        /// </summary>
        /// <param name="context">The shelving context.</param>
        /// <param name="shelved">if set to <c>true</c> shelved.</param>
        /// <param name="oneShot">if set to <c>true</c> for a one shot shelve..</param>
        /// <param name="shelvingTime">The duration of a timed shelve.</param>
        public virtual void SetShelvingState(
            ISystemContext context,
            bool shelved,
            bool oneShot,
            double shelvingTime)
        {
            if (ShelvingState == null)
            {
                return;
            }

            using TransitionScope transition = EnterTransition(context);
            UpdateShelvingState(context, shelved, oneShot, shelvingTime);
            NotifyStateChange(context);
        }

        /// <summary>
        /// Sets the shelving state and awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The shelving context.</param>
        /// <param name="shelved">Whether the condition is shelved.</param>
        /// <param name="oneShot">Whether the condition is shelved for one shot.</param>
        /// <param name="shelvingTime">The duration of a timed shelf.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// Derived classes that customize <see cref="SetShelvingState"/> must also override this method.
        /// </remarks>
        public virtual async ValueTask SetShelvingStateAsync(
            ISystemContext context,
            bool shelved,
            bool oneShot,
            double shelvingTime,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShelvingState == null)
            {
                return;
            }

            await ChangeAsync(
                context,
                () =>
                {
                    UpdateShelvingState(context, shelved, oneShot, shelvingTime);
                    NotifyStateChange(context);
                },
                CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Updates shelving state without dispatching state-change notifications. The caller is in a transition.
        /// </summary>
        private void UpdateShelvingState(
            ISystemContext context,
            bool shelved,
            bool oneShot,
            double shelvingTime)
        {
            if (!shelved && IsExpiryOutdated())
            {
                // OnTimedUnshelve ends an expired shelving only.
                return;
            }

            ShelvedStateMachineState shelvingState = ShelvingState!; // null check above
            StopShelvingTimers();
            UnshelveTime = DateTime.MinValue;

            if (!shelved)
            {
                m_oneShot = false;
                if ((SuppressedState == null || !SuppressedState.Id!.Value) &&
                    (OutOfServiceState == null || !OutOfServiceState.Id!.Value)) // Id is created with SuppressedState/OutOfServiceState
                {
                    SuppressedOrShelved!.Value = false; // SuppressedOrShelved is created with the alarm
                }

                shelvingState.UnshelveTime!.Value = 0.0; // UnshelveTime is created with ShelvingState

                shelvingState.CauseProcessingCompleted(
                    context,
                    Methods.ShelvedStateMachineType_Unshelve);
            }
            else
            {
                SuppressedOrShelved!.Value = true; // SuppressedOrShelved is created with the alarm
                m_oneShot = oneShot;

                // Unshelve time is still valid even for OneShotShelved -  See Mantis 6462

                double maxTimeShelved = double.MaxValue;
                if (MaxTimeShelved is { } maxTime && maxTime.Value > 0)
                {
                    maxTimeShelved = maxTime.Value;
                }

                double shelveTime = maxTimeShelved;

                uint state = Methods.ShelvedStateMachineType_OneShotShelve;
                if (!oneShot)
                {
                    if (shelvingTime > 0 && shelvingTime < shelveTime)
                    {
                        shelveTime = shelvingTime;
                    }
                    state = Methods.ShelvedStateMachineType_TimedShelve;
                }

                shelvingState.UnshelveTime!.Value = shelveTime; // UnshelveTime is created with ShelvingState

                if (shelveTime >= double.MaxValue)
                {
                    // A one shot shelve without MaxTimeShelved lasts until the alarm
                    // goes inactive or is unshelved (Part 9 5.8.17.1): no unshelve timer.
                    UnshelveTime = DateTime.MaxValue;
                }
                else
                {
                    TimeProvider clock = TimeProvider;
                    DateTime now = clock.GetUtcNow().UtcDateTime;
                    UnshelveTime = shelveTime < (DateTime.MaxValue - now).TotalMilliseconds
                        ? now.AddMilliseconds(shelveTime)
                        : DateTime.MaxValue;

                    // the unshelve timer measures the shelve time on the monotonic clock,
                    // so a step of the wall clock does not change when the alarm is unshelved.
                    m_shelveTime = shelveTime;
                    m_shelvingClock = clock;
                    m_shelveStartTimestamp = clock.GetTimestamp();

                    m_updateUnshelveTimer = clock.CreateTimer(
                        OnUnshelveTimeUpdate,
                        context,
                        TimeSpan.FromMilliseconds(UnshelveTimeUpdateRate),
                        TimeSpan.FromMilliseconds(UnshelveTimeUpdateRate));

                    m_unshelveTimer = clock.CreateTimer(
                        OnTimerExpired,
                        context,
                        GetUnshelveTimerDueTime(shelveTime),
                        Timeout.InfiniteTimeSpan);
                }

                shelvingState.CauseProcessingCompleted(context, state);
            }

            shelvingState.UnshelveTime?.Timestamp = UtcNow;

            UpdateEffectiveState(context);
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

                if (!IsBranch() && ActiveState!.Id!.Value) // alarm conditions always have ActiveState/Id
                {
                    retainState = true;
                }

                if (!IsBranch() && LatchedState is { } latchedState && latchedState.Id!.Value)
                {
                    retainState = true;
                }
            }

            return retainState;
        }

        /// <summary>
        /// Returns the method with the specified NodeId or MethodDeclarationId.  Looks specifically for
        /// Shelving State Methods
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="methodId">The identifier for the method to find.</param>
        /// <returns>Returns the method. Null if no method found.</returns>
        /// <remarks>
        /// It is possible to call ShelvingState Methods by using only the ConditionId (1.04 Part 9 5.8.10.4).
        /// Look to the Shelving State object for the method if it cannot be found by the normal mechanism.
        /// </remarks>
        public override MethodState? FindMethod(ISystemContext context, NodeId methodId)
        {
            MethodState? method = base.FindMethod(context, methodId);

            if (method == null && ShelvingState is { } shelvingState)
            {
                method = shelvingState.FindMethod(context, methodId);
            }

            return method;
        }

        /// <summary>
        /// Raised when the alarm is shelved.
        /// </summary>
        /// <remarks>
        /// Return code can be used to cancel the operation.
        /// </remarks>
        public AlarmConditionShelveEventHandler OnShelve;

        /// <summary>
        /// Raised when the timed shelving period expires.
        /// </summary>
        public AlarmConditionTimedUnshelveEventHandler OnTimedUnshelve;

        /// <summary>
        /// Raised periodically when the shelving state is not Unshelved to update the UnshelveTimeValue.
        /// </summary>
        public AlarmConditionUnshelveTimeValueEventHandler OnUpdateUnshelveTime;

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

            var builder = new StringBuilder();

            TwoStateVariableState activeState = ActiveState!; // alarm conditions always have ActiveState
            string? locale = activeState.Value.Locale;

            if (activeState.Id!.Value) // Id is created with ActiveState
            {
                if (activeState.EffectiveDisplayName is { } effectiveDisplayName &&
                    !effectiveDisplayName.Value.IsNullOrEmpty)
                {
                    builder.Append(effectiveDisplayName.Value);
                }
                else
                {
                    builder.Append(activeState.Value);
                }
            }
            else
            {
                builder.Append(activeState.Value);
            }

            LocalizedText suppressedState = default;

            if (SuppressedState is { } suppressedStateNode && suppressedStateNode.Id!.Value) // Id is created with SuppressedState
            {
                suppressedState = suppressedStateNode.Value;
            }

            if (OutOfServiceState is { } outOfServiceNode && outOfServiceNode.Id!.Value) // Id is created with OutOfServiceState
            {
                suppressedState = outOfServiceNode.Value;
            }

            if (ShelvingState is { } shelvingState &&
                shelvingState.CurrentState!.Id!.Value != ObjectIds.ShelvedStateMachineType_Unshelved) // CurrentState/Id are populated by the state machine ctor
            {
                suppressedState = shelvingState.CurrentState.Value;
            }

            if (!suppressedState.IsNullOrEmpty)
            {
                builder.Append(" | ")
                    .Append(suppressedState);
            }

            if (LatchedState is { } latchedStateNode && latchedStateNode.Id!.Value) // Id is created with LatchedState
            {
                builder.Append(" | ")
                    .Append(latchedStateNode.Value);
            }

            LocalizedText ackState = default;

            if (ConfirmedState is { } confirmedState && !confirmedState.Id!.Value) // Id is created with ConfirmedState
            {
                ackState = confirmedState.Value;
            }

            if (AckedState is { } ackedState && !ackedState.Id!.Value) // Id is created with AckedState
            {
                ackState = ackedState.Value;
            }

            if (!ackState.IsNullOrEmpty)
            {
                builder.Append(" | ")
                    .Append(ackState);
            }

            var effectiveState = new LocalizedText(locale, builder.ToString()); // LocalizedText accepts null locale; ! suppresses overload-resolution warning

            SetEffectiveSubState(context, effectiveState, DateTime.MinValue);
        }

        /// <summary>
        /// Checks whether the OneShotShelve method is executable.
        /// </summary>
        protected ServiceResult OnReadUnshelveTime(
            ISystemContext context,
            NodeState node,
            ref Variant value)
        {
            if (!ReferenceEquals(t_countdown, this))
            {
                value = GetTimeToUnshelve();
                return ServiceResult.Good;
            }

            // An observer of the countdown reads the time after a transition of another thread, not during it.
            lock (TransitionLock)
            {
                value = GetTimeToUnshelve();
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Gets the milliseconds until the alarm is unshelved.
        /// </summary>
        private double GetTimeToUnshelve()
        {
            double delta = 0;
            DateTime unshelveTime = UnshelveTime;

            if (unshelveTime == DateTime.MaxValue)
            {
                // unbounded (one shot) shelve.
                delta = double.MaxValue;
            }
            else if (unshelveTime != DateTime.MinValue)
            {
                delta = Math.Max(0, (unshelveTime - m_shelvingClock.GetUtcNow().UtcDateTime).TotalMilliseconds);
            }
            return delta;
        }

        /// <summary>
        /// Checks whether the OneShotShelve method is executable.
        /// </summary>
        protected ServiceResult IsOneShotShelveExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = ShelvingState!.IsCausePermitted( // alarm conditions with shelving always have ShelvingState
                context,
                Methods.ShelvedStateMachineType_OneShotShelve,
                false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the OneShotShelve method.
        /// </summary>
        protected virtual ServiceResult OnOneShotShelve(
            ISystemContext context,
            MethodState method)
        {
            ServiceResult? error = null;

            try
            {
                if (!EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
                {
                    return error = StatusCodes.BadConditionDisabled;
                }

                if (!ShelvingState!.IsCausePermitted( // alarm conditions with shelving always have ShelvingState
                    context,
                    Methods.ShelvedStateMachineType_OneShotShelve,
                    false))
                {
                    return error = StatusCodes.BadConditionAlreadyShelved;
                }

                if (OnShelve == null)
                {
                    return error = StatusCodes.BadNotSupported;
                }

                error = ChangeByMethod(context, () => OnShelve(context, this, true, true, 0), null);
            }
            catch (Exception ex)
            {
                // a failed shelve must not be audited as successful.
                error = ServiceResult.Create(ex, StatusCodes.BadUnexpectedError, "Unexpected error shelving a Condition.");
                throw;
            }
            finally
            {
                if (AreEventsMonitored)
                {
                    var e = new AuditConditionShelvingEventState(null);

                    var info = new TranslationInfo(
                        "AuditConditionOneShotShelve",
                        "en-US",
                        "The OneShotShelve method was called.");

                    e.Initialize(
                        context,
                        this,
                        EventSeverity.Low,
                        new LocalizedText(info),
                        ServiceResult.IsGood(error),
                        UtcNow.ToDateTime());

                    e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                    e.SetChildValue(context, BrowseNames.SourceName, "Method/OneShotShelve", false);

                    e.SetChildValue(context, BrowseNames.MethodId, method.NodeId, false);
                    e.SetChildValue(context, BrowseNames.ShelvingTime, Variant.Null, false);

                    ReportEvent(context, e);
                }
            }

            return error;
        }

        /// <summary>
        /// Checks whether the TimedShelve method is executable.
        /// </summary>
        protected ServiceResult IsTimedShelveExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = ShelvingState!.IsCausePermitted( // alarm conditions with shelving always have ShelvingState
                context,
                Methods.ShelvedStateMachineType_TimedShelve,
                false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the TimedShelve method.
        /// </summary>
        protected virtual ServiceResult OnTimedShelve(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            double shelvingTime)
        {
            ServiceResult? error = null;

            try
            {
                if (!EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
                {
                    return error = StatusCodes.BadConditionDisabled;
                }

                if (!(shelvingTime > 0) ||
                    double.IsInfinity(shelvingTime) ||
                    (MaxTimeShelved is { } maxTimeShelved && shelvingTime > maxTimeShelved.Value))
                {
                    return error = StatusCodes.BadShelvingTimeOutOfRange;
                }

                if (!ShelvingState!.IsCausePermitted( // alarm conditions with shelving always have ShelvingState
                    context,
                    Methods.ShelvedStateMachineType_TimedShelve,
                    false))
                {
                    return error = StatusCodes.BadConditionAlreadyShelved;
                }

                if (OnShelve == null)
                {
                    return error = StatusCodes.BadNotSupported;
                }

                error = ChangeByMethod(context, () => OnShelve(context, this, true, false, shelvingTime), null);
            }
            catch (Exception ex)
            {
                // a failed shelve must not be audited as successful.
                error = ServiceResult.Create(ex, StatusCodes.BadUnexpectedError, "Unexpected error shelving a Condition.");
                throw;
            }
            finally
            {
                if (AreEventsMonitored)
                {
                    var e = new AuditConditionShelvingEventState(null);

                    var info = new TranslationInfo(
                        "AuditConditionTimedShelve",
                        "en-US",
                        "The TimedShelve method was called.");

                    e.Initialize(
                        context,
                        this,
                        EventSeverity.Low,
                        new LocalizedText(info),
                        ServiceResult.IsGood(error),
                        UtcNow.ToDateTime());

                    e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                    e.SetChildValue(context, BrowseNames.SourceName, "Method/TimedShelve", false);

                    e.SetChildValue(context, BrowseNames.MethodId, method.NodeId, false);
                    e.SetChildValue(
                        context,
                        BrowseNames.InputArguments,
                        Variant.From([Variant.From(shelvingTime)]),
                        false);

                    e.SetChildValue(context, BrowseNames.ShelvingTime, shelvingTime, false);

                    ReportEvent(context, e);
                }
            }

            return error;
        }

        /// <summary>
        /// Checks whether the Unshelve method is executable.
        /// </summary>
        protected ServiceResult IsUnshelveExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = ShelvingState!.IsCausePermitted( // alarm conditions with shelving always have ShelvingState
                context,
                Methods.ShelvedStateMachineType_Unshelve,
                false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the Unshelve method.
        /// </summary>
        protected virtual ServiceResult OnUnshelve(
            ISystemContext context,
            MethodState method)
        {
            ServiceResult? error = null;

            try
            {
                if (!EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
                {
                    return error = StatusCodes.BadConditionDisabled;
                }

                if (!ShelvingState!.IsCausePermitted( // alarm conditions with shelving always have ShelvingState
                    context,
                    Methods.ShelvedStateMachineType_Unshelve,
                    false))
                {
                    return error = StatusCodes.BadConditionNotShelved;
                }

                if (OnShelve == null)
                {
                    return error = StatusCodes.BadNotSupported;
                }

                error = ChangeByMethod(context, () => OnShelve(context, this, false, false, 0), null);
            }
            catch (Exception ex)
            {
                // a failed unshelve must not be audited as successful.
                error = ServiceResult.Create(ex, StatusCodes.BadUnexpectedError, "Unexpected error unshelving a Condition.");
                throw;
            }
            finally
            {
                // raise the audit event.
                if (AreEventsMonitored)
                {
                    var e = new AuditConditionShelvingEventState(null);

                    var info = new TranslationInfo(
                        "AuditConditionUnshelve",
                        "en-US",
                        "The Unshelve method was called.");

                    e.Initialize(
                        context,
                        this,
                        EventSeverity.Low,
                        new LocalizedText(info),
                        ServiceResult.IsGood(error),
                        UtcNow.ToDateTime());

                    e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                    e.SetChildValue(context, BrowseNames.SourceName, "Method/UnShelve", false);

                    e.SetChildValue(context, BrowseNames.MethodId, method.NodeId, false);
                    e.SetChildValue(context, BrowseNames.ShelvingTime, Variant.Null, false);

                    ReportEvent(context, e);
                }
            }

            return error;
        }

        /// <summary>
        /// Called when timed shelve period expires.
        /// </summary>
        private void OnTimerExpired(object? state)
        {
            try
            {
                long shelving;
                lock (TransitionLock)
                {
                    // the alarm was unshelved or deleted while this callback was waiting.
                    if (m_shelveTime <= 0)
                    {
                        return;
                    }
                    shelving = m_shelving;

                    // shelve times beyond the maximum timer due time are re-armed until reached. A shelving ends
                    // after the method that began it reported it.
                    double remaining = IsHandlerRunning ? 1 : GetRemainingShelveTime();
                    if (remaining >= 1 && m_unshelveTimer is { } timer)
                    {
                        timer.Change(GetUnshelveTimerDueTime(remaining), Timeout.InfiniteTimeSpan);
                        return;
                    }
                }

                // The handler can only end the shelving that expired, not one a client starts just now.
                (AlarmConditionState Alarm, long Shelving)? outer = t_expiring;
                t_expiring = (this, shelving);
                try
                {
                    // Timer state is the system context passed at construction.
                    OnTimedUnshelve?.Invoke((ISystemContext)state!, this);
                }
                finally
                {
                    t_expiring = outer;
                }
                OnUnshelveTimeUpdate(state);
            }
            catch (Exception e)
            {
                m_logger.UnshelveError(e);
            }
        }

        /// <summary>
        /// Returns a timer due time for the shelve time clamped to the range a timer supports.
        /// </summary>
        private static TimeSpan GetUnshelveTimerDueTime(double milliseconds)
        {
            return TimeSpan.FromMilliseconds(Math.Min(Math.Max(milliseconds, 0), kMaxTimerDueTime));
        }

        /// <summary>
        /// Called when shelved state is not Unshelved to update the UnshelveTime value.
        /// </summary>
        private void OnUnshelveTimeUpdate(object? state)
        {
            try
            {
                var context = (ISystemContext)state!; // Timer state is the system context passed at construction
                PropertyState<double> shelvingUnshelveTime = ShelvingState!.UnshelveTime!; // ShelvingState/UnshelveTime are populated when this timer is active
                NodeStateChangeMasks changes;
                lock (TransitionLock)
                {
                    // the alarm was unshelved or deleted while this callback was waiting.
                    if (m_shelveTime <= 0)
                    {
                        return;
                    }

                    double unshelveTime = GetTimeToUnshelve();
                    if (unshelveTime == shelvingUnshelveTime.Value)
                    {
                        return;
                    }

                    // The changes of a transition belong to its own notification, also that of this variable. It
                    // reports the new time, too.
                    bool isReported = IsNotificationPending &&
                        shelvingUnshelveTime.ChangeMasks != NodeStateChangeMasks.None;
                    shelvingUnshelveTime.Value = unshelveTime;
                    if (isReported)
                    {
                        return;
                    }
                    changes = shelvingUnshelveTime.TakeChangeMasks();
                }

                AlarmConditionState? outer = t_countdown;
                t_countdown = this;
                try
                {
                    shelvingUnshelveTime.ReportChangeMasks(context, changes);
                }
                finally
                {
                    t_countdown = outer;
                }
            }
            catch (Exception e)
            {
                m_logger.UpdateUnshelveTimeError(e);
            }
        }

        /// <summary>
        /// The maximum due time (in milliseconds) supported by a timer.
        /// </summary>
        private const double kMaxTimerDueTime = 4294967294.0;

        private readonly ILogger m_logger;

        // The shelving state and its timers, protected by the transition lock.
        private bool m_oneShot;
        private double m_shelveTime;
        private long m_shelveStartTimestamp;

        /// <summary>
        /// The clock the current shelving is measured with.
        /// </summary>
        private TimeProvider m_shelvingClock = TimeProvider.System;
        private ITimer? m_unshelveTimer;
        private ITimer? m_updateUnshelveTimer;

        /// <summary>
        /// Counts the ends of the shelving timers, to tell an expired shelving from a later one.
        /// </summary>
        private long m_shelving;

        /// <summary>
        /// The shelving whose end this thread handles.
        /// </summary>
        [ThreadStatic]
        private static (AlarmConditionState Alarm, long Shelving)? t_expiring;

        /// <summary>
        /// The alarm whose countdown this thread reports.
        /// </summary>
        [ThreadStatic]
        private static AlarmConditionState? t_countdown;
    }

    /// <summary>
    /// Used to receive notifications when a alarm is shelved or unshelved.
    /// </summary>
    /// <param name="context">The current system context.</param>
    /// <param name="alarm">The alarm that raised the event.</param>
    /// <param name="shelving">True if the condition is being shelved.</param>
    /// <param name="oneShot">True if the condition is being until it goes inactive (i.e. OneShotShelve).</param>
    /// <param name="shelvingTime">How long to shelve the condition.</param>
    public delegate ServiceResult AlarmConditionShelveEventHandler(
        ISystemContext context,
        AlarmConditionState alarm,
        bool shelving,
        bool oneShot,
        double shelvingTime);

    /// <summary>
    /// Used to receive notifications when the timed shelve period elapses for an alarm.
    /// </summary>
    /// <param name="context">The current system context.</param>
    /// <param name="alarm">The alarm that raised the event.</param>
    public delegate ServiceResult AlarmConditionTimedUnshelveEventHandler(
        ISystemContext context,
        AlarmConditionState alarm);

    /// <summary>
    /// Used to receive notifications when the shelving state is either OneShotShelved or TimedShelved.
    /// Updates the value of the UnshelveTime
    /// </summary>
    /// <param name="context">The current system context.</param>
    /// <param name="alarm">The alarm that raised the event.</param>
    public delegate ServiceResult AlarmConditionUnshelveTimeValueEventHandler(
        ISystemContext context,
        AlarmConditionState alarm);

    /// <summary>
    /// Source-generated log messages for <see cref="AlarmConditionState"/>.
    /// </summary>
    internal static partial class AlarmConditionStateLog
    {
        [LoggerMessage(EventId = CoreTypesEventIds.AlarmConditionState + 0, Level = LogLevel.Error,
            Message = "Unexpected error unshelving alarm.")]
        public static partial void UnshelveError(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = CoreTypesEventIds.AlarmConditionState + 1, Level = LogLevel.Error,
            Message = "Unexpected error updating UnshelveTime.")]
        public static partial void UpdateUnshelveTimeError(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = CoreTypesEventIds.AlarmConditionState + 2, Level = LogLevel.Error,
            Message = "An event of condition {NodeId} was rejected. It is delivered again with the next one.")]
        public static partial void EventDeliveryFailed(this ILogger logger, Exception exception, NodeId nodeId);
    }
}
