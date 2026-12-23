// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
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
        public static IAlarmBuilder<TState> WithSeverities<TState>(
            this IAlarmBuilder<TState> builder,
            EventSeverity? highHigh = null,
            EventSeverity? high = null,
            EventSeverity? low = null,
            EventSeverity? lowLow = null)
            where TState : LimitAlarmState
        {
            TState alarm = GetAlarm(builder);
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
            alarm.BindAddedMethods(context);
            return builder;
        }

        /// <summary>
        /// Lets clients shelve the alarm, once or for a time.
        /// </summary>
        /// <remarks>
        /// The alarm is unshelved when the requested time or <paramref name="maxTimeShelved"/> is over. This is
        /// reported as one event under the conditions that apply to the Unshelve method: the alarm is enabled
        /// and <see cref="ConditionState.AutoReportStateChanges"/> is set, which every evaluation does.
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
            builder.Materialize(alarm.ShelvingState, c => alarm.AddShelvingState(c).ShelvingState);
            builder.Materialize(alarm.MaxTimeShelved, c => alarm.AddMaxTimeShelved(c).MaxTimeShelved).Value =
                maxTimeShelved.TotalMilliseconds;

            // A client can unshelve the alarm just when its time ends: only one of both changes the state.
            var shelvingLock = new Lock();
            alarm.OnShelve = (context, condition, shelving, oneShot, duration) =>
            {
                lock (shelvingLock)
                {
                    if (!shelving && !condition.IsShelved)
                    {
                        return StatusCodes.BadConditionNotShelved;
                    }
                    condition.SetShelvingState(context, shelving, oneShot, duration);
                }
                return ServiceResult.Good;
            };
            alarm.OnTimedUnshelve = (context, condition) =>
            {
                lock (shelvingLock)
                {
                    if (!condition.IsShelved)
                    {
                        return ServiceResult.Good;
                    }
                    condition.SetShelvingState(context, false, false, 0);
                    if (condition.AutoReportStateChanges && condition.EnabledState!.Id!.Value)
                    {
                        condition.Message!.Value = new LocalizedText("en", "The shelving time expired.");
                    }
                }
                condition.ReportShelvingExpired(context);
                return ServiceResult.Good;
            };
            alarm.SetShelvingState(context, false, false, 0);
            alarm.BindAddedMethods(context);
            return builder;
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
            builder.Materialize(alarm.SuppressedState, c => alarm.AddSuppressedState(c).SuppressedState);
            if (clientMethods)
            {
                builder.Materialize(alarm.Suppress, c => alarm.AddSuppress(c).Suppress);
                builder.Materialize(alarm.Unsuppress, c => alarm.AddUnsuppress(c).Unsuppress);
            }
            alarm.SetSuppressedState(context, false);
            alarm.BindAddedMethods(context);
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
            builder.Materialize(alarm.OutOfServiceState, c => alarm.AddOutOfServiceState(c).OutOfServiceState);
            if (clientMethods)
            {
                builder.Materialize(alarm.RemoveFromService, c => alarm.AddRemoveFromService(c).RemoveFromService);
                builder.Materialize(alarm.PlaceInService, c => alarm.AddPlaceInService(c).PlaceInService);
            }
            alarm.SetOutOfServiceState(context, false);
            alarm.BindAddedMethods(context);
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
            builder.Materialize(alarm.SilenceState, c => alarm.AddSilenceState(c).SilenceState);
            if (clientMethods)
            {
                builder.Materialize(alarm.Silence, c => alarm.AddSilence(c).Silence);
            }
            alarm.SetSilenceState(context, false);
            alarm.BindAddedMethods(context);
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
            builder.Materialize(alarm.LatchedState, c => alarm.AddLatchedState(c).LatchedState);
            builder.Materialize(alarm.Reset, c => alarm.AddReset(c).Reset);
            alarm.SetLatchedState(context, false);
            alarm.BindAddedMethods(context);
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

        private static TState GetAlarm<TState>(IAlarmBuilder<TState> builder)
            where TState : ConditionState
        {
            return builder == null ? throw new ArgumentNullException(nameof(builder)) : builder.Alarm;
        }
    }
}
