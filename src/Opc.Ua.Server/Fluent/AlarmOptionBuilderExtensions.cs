// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.Server.Alarms;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Extension methods that add the optional parts of an alarm: shelving, suppression, latching and others.
    /// </summary>
    /// <remarks>
    /// The states, methods and properties are created as children of the alarm, and the methods work without
    /// further handlers.
    /// </remarks>
    public static class AlarmOptionBuilderExtensions
    {
        /// <summary>
        /// Adds a severity for each limit, which the evaluation of the alarm uses. Pass null for a limit that
        /// uses the severity of the evaluation options.
        /// </summary>
        /// <typeparam name="TState">The limit alarm type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <param name="highHigh">The severity beyond the HighHighLimit.</param>
        /// <param name="high">The severity beyond the HighLimit.</param>
        /// <param name="low">The severity beyond the LowLimit.</param>
        /// <param name="lowLow">The severity beyond the LowLowLimit.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ServiceResultException">A severity is not between 1 and 1000.</exception>
        public static IAlarmBuilder<TState> WithSeverities<TState>(
            this IAlarmBuilder<TState> builder,
            EventSeverity? highHigh = null,
            EventSeverity? high = null,
            EventSeverity? low = null,
            EventSeverity? lowLow = null)
            where TState : LimitAlarmState
        {
            TState alarm = GetAlarm(builder);
            CheckSeverity(alarm, highHigh);
            CheckSeverity(alarm, high);
            CheckSeverity(alarm, low);
            CheckSeverity(alarm, lowLow);
            if (highHigh is { } highHighSeverity)
            {
                builder.Materialize(alarm.SeverityHighHigh, c => alarm.AddSeverityHighHigh(c).SeverityHighHigh)
                    .Value = (ushort)highHighSeverity;
            }
            if (high is { } highSeverity)
            {
                builder.Materialize(alarm.SeverityHigh, c => alarm.AddSeverityHigh(c).SeverityHigh)
                    .Value = (ushort)highSeverity;
            }
            if (low is { } lowSeverity)
            {
                builder.Materialize(alarm.SeverityLow, c => alarm.AddSeverityLow(c).SeverityLow)
                    .Value = (ushort)lowSeverity;
            }
            if (lowLow is { } lowLowSeverity)
            {
                builder.Materialize(alarm.SeverityLowLow, c => alarm.AddSeverityLowLow(c).SeverityLowLow)
                    .Value = (ushort)lowLowSeverity;
            }
            return builder;
        }

        /// <summary>
        /// Lets clients confirm the alarm after its acknowledgement.
        /// </summary>
        /// <typeparam name="TState">The condition type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <returns>The builder.</returns>
        public static IAlarmBuilder<TState> WithConfirm<TState>(this IAlarmBuilder<TState> builder)
            where TState : AcknowledgeableConditionState
        {
            TState alarm = GetAlarm(builder);
            ISystemContext context = builder.Builder.Builder.Context;
            bool isNew = alarm.ConfirmedState == null;
            builder.Materialize(alarm.ConfirmedState, c => alarm.AddConfirmedState(c).ConfirmedState);
            builder.Materialize(alarm.Confirm, c => alarm.AddConfirm(c).Confirm);
            if (isNew)
            {
                alarm.SetConfirmedState(context, true);
            }
            alarm.BindAddedMethods();
            return builder;
        }

        /// <summary>
        /// Lets clients shelve the alarm, once or for a time.
        /// </summary>
        /// <remarks>
        /// The alarm is unshelved when the requested time or <paramref name="maxTimeShelved"/> is over. This is
        /// reported as one event under the conditions that apply to the Unshelve method: the alarm is enabled
        /// and <see cref="ConditionState.AutoReportStateChanges"/> is set, which every evaluation does. If your
        /// code set <see cref="AlarmConditionState.OnShelve"/> or
        /// <see cref="AlarmConditionState.OnTimedUnshelve"/> before, that handler stays and changes the state.
        /// </remarks>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <param name="maxTimeShelved">The longest time the alarm stays shelved.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="maxTimeShelved"/> is not positive.
        /// </exception>
        public static IAlarmBuilder<TState> WithShelving<TState>(
            this IAlarmBuilder<TState> builder,
            TimeSpan maxTimeShelved)
            where TState : AlarmConditionState
        {
            TState alarm = GetAlarm(builder);
            if (maxTimeShelved <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTimeShelved));
            }
            ISystemContext context = builder.Builder.Builder.Context;
            bool isNew = alarm.ShelvingState?.CurrentState?.Id is not { Value.IsNull: false };
            builder.Materialize(alarm.ShelvingState, c => alarm.AddShelvingState(c).ShelvingState);
            builder.Materialize(alarm.MaxTimeShelved, c => alarm.AddMaxTimeShelved(c).MaxTimeShelved).Value =
                maxTimeShelved.TotalMilliseconds;
            // An alarm of the application can handle the shelving itself.
            alarm.OnShelve ??= static (context, condition, shelving, oneShot, duration) =>
            {
                if (!shelving)
                {
                    return condition.TryUnshelve(context)
                        ? ServiceResult.Good
                        : StatusCodes.BadConditionNotShelved;
                }
                return condition.TryShelve(context, oneShot, duration)
                    ? ServiceResult.Good
                    : StatusCodes.BadConditionAlreadyShelved;
            };
            alarm.OnTimedUnshelve ??= static (context, condition) =>
            {
                condition.EndExpiredShelving(context, new LocalizedText("en", "The shelving time expired."));
                return ServiceResult.Good;
            };

            // No shelving time of a removed alarm ends.
            alarm.StateChanged -= StopShelvingOfRemovedAlarm;
            alarm.StateChanged += StopShelvingOfRemovedAlarm;
            if (isNew)
            {
                alarm.SetShelvingState(context, false, false, 0);
            }
            alarm.BindAddedMethods();
            return builder;
        }

        private static void StopShelvingOfRemovedAlarm(
            ISystemContext context, NodeState node, NodeStateChangeMasks changes)
        {
            if ((changes & NodeStateChangeMasks.Deleted) != 0)
            {
                ((AlarmConditionState)node).StopShelvingTimers();
            }
        }

        /// <summary>
        /// Lets clients suppress the alarm. The server can use
        /// <see cref="AlarmConditionState.SetSuppressedState(ISystemContext, bool)"/> or an
        /// <see cref="AlarmSuppressionEngine"/>.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <param name="clientMethods">
        /// Whether to add the methods; false if only the server changes the state.
        /// </param>
        /// <returns>The builder.</returns>
        public static IAlarmBuilder<TState> WithSuppression<TState>(
            this IAlarmBuilder<TState> builder, bool clientMethods = true)
            where TState : AlarmConditionState
        {
            TState alarm = GetAlarm(builder);
            ISystemContext context = builder.Builder.Builder.Context;
            bool isNew = IsNew(alarm.SuppressedState);
            builder.Materialize(alarm.SuppressedState, c => alarm.AddSuppressedState(c).SuppressedState);
            if (clientMethods)
            {
                builder.Materialize(alarm.Suppress, c => alarm.AddSuppress(c).Suppress);
                builder.Materialize(alarm.Unsuppress, c => alarm.AddUnsuppress(c).Unsuppress);
            }
            if (isNew)
            {
                alarm.SetSuppressedState(context, false);
            }
            alarm.BindAddedMethods();
            return builder;
        }

        /// <summary>
        /// Lets clients take the alarm out of service.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <param name="clientMethods">
        /// Whether to add the methods; false if only the server changes the state.
        /// </param>
        /// <returns>The builder.</returns>
        public static IAlarmBuilder<TState> WithOutOfService<TState>(
            this IAlarmBuilder<TState> builder, bool clientMethods = true)
            where TState : AlarmConditionState
        {
            TState alarm = GetAlarm(builder);
            ISystemContext context = builder.Builder.Builder.Context;
            bool isNew = IsNew(alarm.OutOfServiceState);
            builder.Materialize(alarm.OutOfServiceState, c => alarm.AddOutOfServiceState(c).OutOfServiceState);
            if (clientMethods)
            {
                builder.Materialize(alarm.RemoveFromService, c => alarm.AddRemoveFromService(c).RemoveFromService);
                builder.Materialize(alarm.PlaceInService, c => alarm.AddPlaceInService(c).PlaceInService);
            }
            if (isNew)
            {
                alarm.SetOutOfServiceState(context, false);
            }
            alarm.BindAddedMethods();
            return builder;
        }

        /// <summary>
        /// Lets clients silence the alarm until it becomes active again.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <param name="clientMethods">
        /// Whether to add the methods; false if only the server changes the state.
        /// </param>
        /// <returns>The builder.</returns>
        public static IAlarmBuilder<TState> WithSilence<TState>(
            this IAlarmBuilder<TState> builder, bool clientMethods = true)
            where TState : AlarmConditionState
        {
            TState alarm = GetAlarm(builder);
            ISystemContext context = builder.Builder.Builder.Context;
            bool isNew = IsNew(alarm.SilenceState);
            builder.Materialize(alarm.SilenceState, c => alarm.AddSilenceState(c).SilenceState);
            if (clientMethods)
            {
                builder.Materialize(alarm.Silence, c => alarm.AddSilence(c).Silence);
            }
            if (isNew)
            {
                alarm.SetSilenceState(context, false);
            }
            alarm.BindAddedMethods();
            return builder;
        }

        /// <summary>
        /// Latches the alarm: once it was active it is retained until a client calls Reset, which needs the
        /// alarm to be inactive, acknowledged and, if supported, confirmed.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <returns>The builder.</returns>
        public static IAlarmBuilder<TState> WithLatching<TState>(this IAlarmBuilder<TState> builder)
            where TState : AlarmConditionState
        {
            TState alarm = GetAlarm(builder);
            ISystemContext context = builder.Builder.Builder.Context;
            bool isNew = IsNew(alarm.LatchedState);
            builder.Materialize(alarm.LatchedState, c => alarm.AddLatchedState(c).LatchedState);
            builder.Materialize(alarm.Reset, c => alarm.AddReset(c).Reset);
            if (isNew)
            {
                // An alarm that is active already must not lose its latch when it returns to normal.
                alarm.SetLatchedState(context, alarm.ActiveState?.Id?.Value == true);
            }
            alarm.BindAddedMethods();
            return builder;
        }

        /// <summary>
        /// Makes the alarm a member of an alarm group.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <param name="group">The group.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="group"/> is <c>null</c>.</exception>
        public static IAlarmBuilder<TState> InAlarmGroup<TState>(
            this IAlarmBuilder<TState> builder,
            AlarmGroupState group)
            where TState : AlarmConditionState
        {
            TState alarm = GetAlarm(builder);
            new AlarmGroup(group ?? throw new ArgumentNullException(nameof(group))).AddMember(alarm);
            return builder;
        }

        /// <summary>
        /// Returns an optional child of the alarm, creating and registering it if it is missing.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <typeparam name="TChild">The type of the child.</typeparam>
        /// <param name="builder">The alarm.</param>
        /// <param name="existing">The child, or null.</param>
        /// <param name="add">Adds the child to the alarm.</param>
        internal static TChild Materialize<TState, TChild>(
            this IAlarmBuilder<TState> builder,
            TChild? existing,
            Func<ISystemContext, TChild?> add)
            where TState : ConditionState
            where TChild : NodeState
        {
            if (existing != null)
            {
                return existing;
            }
            INodeManagerBuilder owner = builder.Builder.Builder;
            FluentNodeRegistration.EnsureGraphAuthoringOpen(owner);
            TChild child = add(owner.Context)!; // the generated Add methods always create the child
            FluentNodeRegistration.RegisterCreatedNode(owner, child);
            return child;
        }

        /// <summary>
        /// Rejects a severity events cannot have.
        /// </summary>
        /// <param name="alarm">The alarm.</param>
        /// <param name="severity">The severity, or null for none.</param>
        /// <exception cref="ServiceResultException">The severity is not between 1 and 1000.</exception>
        internal static void CheckSeverity(ConditionState alarm, EventSeverity? severity)
        {
            if (severity is < EventSeverity.Min or > EventSeverity.Max)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The severities of alarm '{0}' must be between 1 and 1000.",
                    alarm.BrowseName);
            }
        }

        /// <summary>
        /// Returns whether a state is missing or never set. An option keeps the state of an alarm that was in
        /// the address space before.
        /// </summary>
        private static bool IsNew(TwoStateVariableState? state)
        {
            return state == null || (state.Value.IsNull && state.Id?.Value != true);
        }

        private static TState GetAlarm<TState>(IAlarmBuilder<TState> builder)
            where TState : ConditionState
        {
            return builder == null ? throw new ArgumentNullException(nameof(builder)) : builder.Alarm;
        }
    }
}
