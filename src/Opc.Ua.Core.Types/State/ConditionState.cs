// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    public partial class ConditionState
    {
        /// <summary>
        /// Called after a node is created.
        /// </summary>
        protected override void OnAfterCreate(ISystemContext context, NodeState node, CancellationToken ct = default)
        {
            base.OnAfterCreate(context, node, ct);

            BindDefault(Enable, method => method.OnCall = BindMethod(OnEnableCalled));

            BindDefault(Disable, method => method.OnCall = BindMethod(OnDisableCalled));

            BindDefault(AddComment, method => method.OnCall = (c, m, objectId, eventId, comment) =>
                new ValueTask<AddCommentMethodStateResult>(
                    OnAddCommentCalled(c.SystemContext, m, objectId, eventId, comment)));
        }

        /// <summary>
        /// Installs the built-in binding of a condition method, unless the application has
        /// bound the method: the binding is marked as the default, so an application
        /// binding may replace it and is not replaced when the condition initializes again.
        /// </summary>
        /// <typeparam name="T">The method type.</typeparam>
        /// <param name="method">The method; nothing happens when it is null.</param>
        /// <param name="bind">Sets the binding of the method.</param>
        private protected static void BindDefault<T>(T? method, Action<T> bind)
            where T : MethodState
        {
            if (method == null || !method.CanBindDefaultOnCall)
            {
                return;
            }
            bind(method);
            method.MarkOnCallAsDefault();
        }

        /// <summary>
        /// Binds a condition method handler that needs only the context and the method.
        /// </summary>
        private protected static MethodCallHandler BindMethod(
            Func<ISystemContext, MethodState, ServiceResult> handler)
        {
            return (context, call) =>
                new ValueTask<ServiceResult>(handler(context.SystemContext, call.Method));
        }

        /// <summary>
        /// Opts this condition into filtered retain (see OPC UA Part 9, B.1.4): when the
        /// value is true, a monitored item reports one final event as the condition leaves
        /// the scope of that client's where clause, so the client sees Retain go false even
        /// though the condition is unchanged on the server.
        /// </summary>
        /// <remarks>
        /// Part 9 states that the SupportsFilteredRetain Property "is only provided on the
        /// ConditionType", and the standard nodeset accordingly declares no modelling rule
        /// for it, so condition <em>instances</em> do not carry it as an address space child.
        /// This property is therefore deliberately not part of the instance child hierarchy:
        /// it is not returned by <see cref="NodeState.GetChildren"/> and cannot be reached
        /// through <c>FindChild(BrowseNames.SupportsFilteredRetain)</c>. It is the server
        /// side switch that mirrors, per condition, what the type node advertises. A server
        /// that wants clients to browse the flag exposes it on its ConditionType node, which
        /// the generated address space already builds.
        /// <para>
        /// Because the property is not a child, nothing that copies a condition by walking
        /// its children carries it. <see cref="CreateBranch(ISystemContext, NodeId)"/> copies it explicitly, so
        /// branches inherit the parent's setting.
        /// </para>
        /// </remarks>
        public PropertyState<bool>? SupportsFilteredRetain
        {
            get => m_supportsFilteredRetain;
            set
            {
                if (!ReferenceEquals(m_supportsFilteredRetain, value))
                {
                    ChangeMasks |= NodeStateChangeMasks.Children;
                }

                m_supportsFilteredRetain = value;
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether the condition will automatically report an event when a method call completes.
        /// </summary>
        /// <value>
        /// 	<c>true</c> if the condition automatically reports ecents; otherwise, <c>false</c>.
        /// </value>
        public bool AutoReportStateChanges { get; set; }

        /// <summary>
        /// Gets or sets an additional retention rule for an enabled condition.
        /// Standard acknowledgement, confirmation, and branch retention rules still apply.
        /// </summary>
        /// <remarks>
        /// The provider receives the condition being evaluated, including when copied to a branch.
        /// It must be non-blocking and must not modify the condition.
        /// </remarks>
        public Func<ConditionState, bool>? RetainStateProvider { get; set; }

        /// <summary>
        /// Called when one or more sub-states change state.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="displayName">The display name for the effective state.</param>
        /// <param name="transitionTime">The transition time.</param>
        public virtual void SetEffectiveSubState(
            ISystemContext context,
            LocalizedText displayName,
            DateTime transitionTime)
        {
            TwoStateVariableState enabledState = EnabledState!; // condition states always have EnabledState after construction
            enabledState.EffectiveDisplayName?.Value = displayName;

            if (enabledState.EffectiveTransitionTime != null)
            {
                if (transitionTime != DateTime.MinValue)
                {
                    enabledState.EffectiveTransitionTime.Value = transitionTime;
                }
                else
                {
                    enabledState.EffectiveTransitionTime.Value = DateTime.UtcNow;
                }
            }
        }

        /// <summary>
        /// Sets the enable state for the condition without raising events.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="enabled">If true the condition is put into the Enabled state.</param>
        /// <remarks>This method ensures all related variables are set correctly.</remarks>
        public virtual void SetEnableState(ISystemContext context, bool enabled)
        {
            if (enabled)
            {
                UpdateStateAfterEnable(context);
            }
            else
            {
                UpdateStateAfterDisable(context);
            }

            EnabledState!.Timestamp = DateTime.UtcNow; // condition states always have EnabledState after construction
            ClearChangeMasks(context, includeChildren: true);
        }

        /// <summary>
        /// Sets the enable state for the condition and awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="enabled">If true the condition is put into the Enabled state.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// Derived classes that customize <see cref="SetEnableState"/> must also override this method.
        /// When the caller retains a serialization gate while invoking or awaiting this method, notification sinks
        /// must not await or synchronously block on an operation that needs the same gate.
        /// </remarks>
        public virtual async ValueTask SetEnableStateAsync(
            ISystemContext context,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (enabled)
            {
                UpdateStateAfterEnable(context);
            }
            else
            {
                UpdateStateAfterDisable(context);
            }

            EnabledState!.Timestamp = DateTime.UtcNow;
            await ClearChangeMasksAsync(context, includeChildren: true, CancellationToken.None)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Sets the severity for the condition without raising events.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="severity">The event severity.</param>
        /// <remarks>This method ensures all related variables are set correctly.</remarks>
        public virtual void SetSeverity(ISystemContext context, EventSeverity severity)
        {
            SetSeverity(context, severity, clearChangeMasks: true);
        }

        /// <summary>
        /// Sets severity attributes and optionally publishes their change masks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="severity">The event severity.</param>
        /// <param name="clearChangeMasks">
        /// Whether to notify state observers now. Otherwise the caller clears change masks after its other updates.
        /// </param>
        public void SetSeverity(ISystemContext context, EventSeverity severity, bool clearChangeMasks)
        {
            ConditionVariableState<ushort> lastSeverity = LastSeverity!; // condition states always have LastSeverity after construction
            PropertyState<ushort> severityProp = Severity!; // condition states always have Severity after construction
            lastSeverity.Value = severityProp.Value;
            severityProp.Value = (ushort)severity;

            lastSeverity.SourceTimestamp?.Value = DateTime.UtcNow;

            lastSeverity.Timestamp = DateTime.UtcNow;
            severityProp.Timestamp = DateTime.UtcNow;
            if (clearChangeMasks)
            {
                ClearChangeMasks(context, includeChildren: true);
            }
        }

        /// <summary>
        /// Sets the severity for the condition and awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="severity">The event severity.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// Derived classes that customize <see cref="SetSeverity(ISystemContext, EventSeverity)"/> must also
        /// override this method. When the caller retains a serialization gate while invoking or awaiting this
        /// method, notification sinks must not await or synchronously block on an operation that needs the same gate.
        /// </remarks>
        public virtual ValueTask SetSeverityAsync(
            ISystemContext context,
            EventSeverity severity,
            CancellationToken cancellationToken = default)
        {
            return SetSeverityAsync(context, severity, clearChangeMasks: true, cancellationToken);
        }

        /// <summary>
        /// Sets severity attributes and optionally awaits state-change notification sinks.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="severity">The event severity.</param>
        /// <param name="clearChangeMasks">Whether to notify state observers now.</param>
        /// <param name="cancellationToken">
        /// The token is checked before mutation; cancellation is not observed after mutation starts.
        /// </param>
        /// <remarks>
        /// This overload does not invoke overrides of <see cref="SetSeverity(ISystemContext, EventSeverity)"/> or
        /// <see cref="SetSeverityAsync(ISystemContext, EventSeverity, CancellationToken)"/>. A derived class that
        /// customizes calls specifying <paramref name="clearChangeMasks"/> must override this overload.
        /// When <paramref name="clearChangeMasks"/> is <see langword="true"/> and the caller retains a serialization
        /// gate while invoking or awaiting this method, notification sinks must not await or synchronously block on
        /// an operation that needs the same gate.
        /// </remarks>
        public virtual async ValueTask SetSeverityAsync(
            ISystemContext context,
            EventSeverity severity,
            bool clearChangeMasks,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SetSeverity(context, severity, clearChangeMasks: false);
            if (clearChangeMasks)
            {
                await ClearChangeMasksAsync(context, includeChildren: true, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Updates the condition after adding a comment.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="comment">The comment.</param>
        /// <param name="clientUserId">The user that added the comment.</param>
        public virtual void SetComment(
            ISystemContext context,
            LocalizedText comment,
            string clientUserId)
        {
            if (Comment != null)
            {
                Comment.Value = comment;
                Comment.SourceTimestamp?.Value = DateTime.UtcNow;

                ClientUserId?.Value = clientUserId;
            }
        }

        /// <summary>
        /// Create a branch based off the original Event
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="branchId">The Desired Branch Id</param>
        /// <returns>ConditionState newly created branch</returns>
        public virtual ConditionState? CreateBranch(ISystemContext context, NodeId branchId)
        {
            return CreateBranch(context, branchId, default);
        }

        /// <summary>
        /// Create a branch based off the original Event
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="branchId">The Desired Branch Id</param>
        /// <param name="time">The Time of the event that reports the new branch, e.g. the time of the change
        /// that ended the state. A null time stands for the current time.</param>
        /// <returns>ConditionState newly created branch</returns>
        /// <remarks>
        /// The branch has its own EventId from the start. The current EventId of the condition identifies the
        /// condition until the condition reports its next event, and the branch afterwards.
        /// </remarks>
        public virtual ConditionState? CreateBranch(ISystemContext context, NodeId branchId, DateTimeUtc time)
        {
            ConditionState? state = null;

            ConditionState? branchedAlarm = CreateBranchInstance();
            if (branchedAlarm != null)
            {
                branchedAlarm.Initialize(context, this);
                branchedAlarm.BranchId!.Value = branchId; // ConditionState.Initialize creates BranchId
                branchedAlarm.AutoReportStateChanges = AutoReportStateChanges;
                branchedAlarm.RetainStateProvider = RetainStateProvider;
                // SupportsFilteredRetain is not an instance child, so Initialize does not
                // carry it over with the rest of the condition. Copy it here, otherwise
                // filtered retain would be silently off for every branch.
                CopySupportsFilteredRetain(context, branchedAlarm);

                // never share an EventId with the condition or with another branch of the same state.
                ByteString eventId = Uuid.NewUuid().ToByteString();
                branchedAlarm.EventId!.Value = eventId; // ConditionState.Initialize creates EventId

                // register the branch first, so whoever handles its first event finds it by the EventId.
                lock (m_branchesLock)
                {
                    (m_branches ??= []).Add(eventId.ToHexString(), branchedAlarm);
                    TransferReportedEventIds(branchedAlarm);
                }
                TrimRemovedBranches();
                branchedAlarm.ReportStateChange(context, false, time);

                state = branchedAlarm;
            }

            return state;
        }

        /// <summary>
        /// Gives the branch its own copy of <see cref="SupportsFilteredRetain"/>.
        /// </summary>
        /// <remarks>
        /// The flag is not part of the instance child hierarchy - see the remarks on
        /// <see cref="SupportsFilteredRetain"/> - so <c>NodeState.Initialize</c>
        /// does not carry it across when the branch is built from its parent. The branch
        /// gets a copy rather than the parent's instance so the two nodes stay separate
        /// address space objects.
        /// </remarks>
        private void CopySupportsFilteredRetain(ISystemContext context, ConditionState branch)
        {
            PropertyState<bool>? source = SupportsFilteredRetain;

            if (source == null)
            {
                branch.SupportsFilteredRetain = null;
                return;
            }

            PropertyState<bool> copy = PropertyState<bool>.With<VariantBuilder>(branch);
            copy.Create(context, source);
            branch.SupportsFilteredRetain = copy;
        }

        /// <summary>
        /// Creates a new instance of the current condition type for branching.
        /// Override in derived types to avoid reflection-based instantiation.
        /// </summary>
        /// <returns>A new instance of the same type as the current condition.</returns>
        [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2072",
            Justification = "Derived ConditionState types are preserved by the server node manager registration.")]
        protected virtual ConditionState? CreateBranchInstance()
        {
            return Activator.CreateInstance(GetType(), this) as ConditionState;
        }

        /// <summary>
        /// Returns a snapshot of the current branches for this ConditionState.
        /// </summary>
        /// <remarks>
        /// Function exists because constructor is in auto generated code.
        /// Returns a snapshot copy so the caller can safely enumerate it
        /// while other threads concurrently modify the branch collection.
        /// If no branches exist, an empty dictionary is returned.
        /// </remarks>
        public Dictionary<string, ConditionState> GetBranches()
        {
            lock (m_branchesLock)
            {
                return m_branches != null
                    ? new Dictionary<string, ConditionState>(m_branches)
                    : [];
            }
        }

        /// <summary>
        /// Finds an event, whether it is the original event, or a branch
        /// </summary>
        /// <param name="eventId">Desired Event Id</param>
        /// <returns>ConditionState branch if it exists</returns>
        public virtual ConditionState? GetEventByEventId(ByteString eventId)
        {
            if (EventId!.Value == eventId) // ConditionState.Initialize creates EventId
            {
                return this;
            }

            return GetBranch(eventId);
        }

        /// <summary>
        /// Determines whether a specified branch exists, and returns it as ConditionState
        /// </summary>
        /// <param name="eventId">Desired Event Id</param>
        /// <returns>ConditionState branch if it exists</returns>
        public ConditionState? GetBranch(ByteString eventId)
        {
            lock (m_branchesLock)
            {
                if (m_branches != null)
                {
                    foreach (ConditionState branchEvent in m_branches.Values)
                    {
                        if (branchEvent.EventId!.Value == eventId) // ConditionState.Initialize creates EventId
                        {
                            return branchEvent;
                        }
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Replace the Event Id of a branch, usually due to an Acknowledgement
        /// </summary>
        /// <param name="originalEventId">Event Id prior to the Acknowledgement</param>
        /// <param name="alarm">Branch, containing the updated EventId to be stored</param>
        protected void ReplaceBranchEvent(ByteString originalEventId, ConditionState alarm)
        {
            string originalKey = originalEventId.ToHexString();
            string newKey = alarm.EventId!.Value.ToHexString(); // ConditionState.Initialize creates EventId

            lock (m_branchesLock)
            {
                m_branches ??= [];
                m_branches.Remove(originalKey);

                // the branch may already be keyed by an older or its current EventId.
                RemoveBranchEntry(alarm);
                m_branches[newKey] = alarm;
            }
        }

        /// <summary>
        /// Remove a specific branch
        /// </summary>
        /// <param name="eventId">The desired event to remove</param>
        protected void RemoveBranchEvent(ByteString eventId)
        {
            string key = eventId.ToHexString();
            ConditionState? branch;

            lock (m_branchesLock)
            {
                if (m_branches == null)
                {
                    return;
                }

                // remove every entry of the branch, not only the one keyed by this EventId.
                if (!m_branches.TryGetValue(key, out branch))
                {
                    foreach (ConditionState candidate in m_branches.Values)
                    {
                        if (candidate.EventId!.Value == eventId) // ConditionState.Initialize creates EventId
                        {
                            branch = candidate;
                            break;
                        }
                    }
                }
                if (branch == null)
                {
                    return;
                }
                RemoveBranchEntry(branch);
            }
            TrimRemovedBranches(branch);
        }

        /// <summary>
        /// Gets the condition, or its existing branch, that reported an event.
        /// </summary>
        /// <param name="eventId">
        /// The EventId of the event, which a later event may have superseded. After <see cref="CreateBranch(ISystemContext, NodeId)"/>
        /// the EventIds of the state that ended identify the branch.
        /// </param>
        /// <returns>
        /// The condition or the branch; null if the EventId is unknown or its branch was removed.
        /// </returns>
        public ConditionState? GetReportedCondition(ByteString eventId)
        {
            return GetEventByEventId(eventId) ??
                (FindReportedEvent(eventId) is { IsLive: true } reported ? reported.Owner : null);
        }

        /// <summary>
        /// Starts a new occurrence of the condition: the EventIds reported so far do not identify the branch
        /// that keeps the state from now on.
        /// </summary>
        /// <remarks>
        /// This happens by itself when a branch is created, when an acknowledged condition becomes
        /// unacknowledged and when an inactive alarm becomes active. Call it before the change for a condition
        /// without an ActiveState that enters a new state while the previous one is still unacknowledged.
        /// </remarks>
        public void BeginOccurrence()
        {
            m_occurrence = new ConditionOccurrence();
        }

        /// <summary>
        /// Clear all branches for this event
        /// </summary>
        public void ClearBranches()
        {
            lock (m_branchesLock)
            {
                m_branches?.Clear();
            }
            TrimRemovedBranches();
        }

        /// <summary>
        /// Updates the value of Retain based off all effective alarm properties
        /// ActiveState, AckedState, ConfirmedState, Branches, Enabled
        /// </summary>
        protected virtual void UpdateRetainState()
        {
            bool retainState = GetRetainState();

            PropertyState<bool> retain = Retain!; // ConditionState.Initialize creates Retain
            if (retain.Value != retainState)
            {
                retain.Value = retainState;
            }
        }

        /// <summary>
        /// Determines the desired Retain state based off Enabled state, and whether there are any branches
        /// </summary>
        /// <remarks>
        /// All implementations of this method should check the enabled state
        /// </remarks>
        protected virtual bool GetRetainState()
        {
            bool retainState = false;

            if (EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                retainState = RetainStateProvider?.Invoke(this) ?? false;
                Dictionary<string, ConditionState> branches = GetBranches();

                foreach (ConditionState branch in branches.Values)
                {
                    branch.UpdateRetainState();
                    if (branch.Retain!.Value) // ConditionState.Initialize creates Retain
                    {
                        retainState = true;
                    }
                }
            }

            return retainState;
        }

        /// <summary>
        /// Get the Number of Branches currently utilized by this event
        /// </summary>
        /// <returns>
        /// Int contain the number of Branches
        /// </returns>
        public virtual int GetBranchCount()
        {
            lock (m_branchesLock)
            {
                return m_branches?.Count ?? 0;
            }
        }

        /// <summary>
        /// Determines if Events are monitored for this event.  If this is a branch, then the original event is checked
        /// </summary>
        /// <returns>
        /// Boolean determining if this event is monitored, and should be reported</returns>
        public bool EventsMonitored()
        {
            bool areEventsMonitored = AreEventsMonitored;

            if (IsBranch())
            {
                areEventsMonitored = Parent!.AreEventsMonitored; // branches always have a Parent set in CreateBranch
            }

            return areEventsMonitored;
        }

        /// <summary>
        /// Raised when the condition is enabled or disabled.
        /// </summary>
        /// <remarks>
        /// Return code can be used to cancel the operation.
        /// </remarks>
        public ConditionEnableEventHandler? OnEnableDisable;

        /// <summary>
        /// Raised when a comment is added to the condition.
        /// </summary>
        /// <remarks>
        /// Return code can be used to cancel the operation.
        /// </remarks>
        public ConditionAddCommentEventHandler? OnAddComment;

        /// <summary>
        /// Handles a condition refresh.
        /// </summary>
        public override void ConditionRefresh(
            ISystemContext context,
            List<IFilterTarget> events,
            bool includeChildren)
        {
            if (Retain!.Value) // ConditionState.Initialize creates Retain
            {
                Dictionary<string, ConditionState> branches = GetBranches();

                foreach (ConditionState branch in branches.Values)
                {
                    branch.ConditionRefresh(context, events, includeChildren);
                }
                events.Add(this);
            }
        }

        /// <summary>
        /// Reports the state change for the condition.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="ignoreDisabledState">if set to <c>true</c> the event is reported event if the condition is in the disabled state.</param>
        protected void ReportStateChange(ISystemContext context, bool ignoreDisabledState)
        {
            ReportStateChange(context, ignoreDisabledState, default);
        }

        /// <summary>
        /// Reports the state change with the given Time. A null time stands for the current time.
        /// </summary>
        private void ReportStateChange(ISystemContext context, bool ignoreDisabledState, DateTimeUtc eventTime)
        {
            // check the disabled state.
            if (!ignoreDisabledState && !EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                return;
            }

            if (AutoReportStateChanges)
            {
                // create a new event instance.
                PropertyState<ByteString> eventId = EventId!; // ConditionState.Initialize creates EventId
                PropertyState<DateTimeUtc> time = Time!; // ConditionState.Initialize creates Time

                // the superseded EventId keeps identifying the state it was reported for.
                ConditionState root = GetRootCondition();
                root.RecordCurrentEventId(this);
                eventId.Value = Uuid.NewUuid().ToByteString();
                root.RecordCurrentEventId(this);

                // the branch table is keyed by EventId: keep the entry of a branch in step
                // with its new EventId (e.g. after a comment on the branch).
                if (!ReferenceEquals(root, this))
                {
                    root.RekeyBranchIfPresent(this);
                }

                DateTimeUtc now = DateTimeUtc.Now;
                time.Value = eventTime.IsNull ? now : eventTime;
                ReceiveTime!.Value = now; // ConditionState.Initialize creates ReceiveTime

                ClearChangeMasks(context, includeChildren: true);

                // report a state change event.
                if (EventsMonitored())
                {
                    var snapshot = new InstanceStateSnapshot();
                    snapshot.Initialize(context, this);
                    ReportEvent(context, snapshot);
                }
            }
        }

        /// <summary>
        /// Updates the effective state for the condition.
        /// </summary>
        /// <param name="context">The context.</param>
        protected virtual void UpdateEffectiveState(ISystemContext context)
        {
            SetEffectiveSubState(context, EnabledState!.Value, DateTime.MinValue); // condition states always have EnabledState after construction
        }

        /// <summary>
        /// Called when the add comment method is called.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="method">The method being called.</param>
        /// <param name="objectId">The id of the object.</param>
        /// <param name="eventId">The identifier for the event which is the target for the comment.</param>
        /// <param name="comment">The comment.</param>
        /// <returns>Any error.</returns>
        protected virtual ServiceResult OnAddCommentCalled(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ByteString eventId,
            LocalizedText comment)
        {
            // before OnAddComment, which may report a new event of the condition.
            ConditionState? branch = ResolveEventId(eventId)?.Owner;
            ServiceResult error = ProcessBeforeAddComment(context, eventId, comment);

            if (ServiceResult.IsGood(error))
            {
                // Part 9 5.5.6: the comment belongs to the event occurrence identified by
                // the EventId. A branch comment is applied (and reported) by the branch only.
                if (branch != null && !ReferenceEquals(branch, this))
                {
                    return branch.OnAddCommentCalled(context, method, objectId, eventId, comment);
                }

                string? currentUserId = GetCurrentUserId(context);
                SetComment(context, comment, currentUserId ?? string.Empty);
            }

            if (EventsMonitored())
            {
                // report a state change event.
                if (ServiceResult.IsGood(error))
                {
                    ReportStateChange(context, false);
                }

                // raise the audit event.
                var e = new AuditConditionCommentEventState(null);

                var info = new TranslationInfo(
                    "AuditConditionComment",
                    "en-US",
                    "The AddComment method was called.");

                e.Initialize(
                    context,
                    this,
                    EventSeverity.Low,
                    new LocalizedText(info),
                    ServiceResult.IsGood(error),
                    DateTime.UtcNow);

                e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                e.SetChildValue(context, BrowseNames.SourceName, "Method/AddComment", false);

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
        /// Gets the current user id from the system context.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <returns>The display name for the current user.</returns>
        protected string? GetCurrentUserId(ISystemContext context)
        {
            return context?.UserId;
        }

        /// <summary>
        /// Does any processing before adding a comment to a condition.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="eventId">The identifier for the event which is the target for the comment.</param>
        /// <param name="comment">The comment.</param>
        protected virtual ServiceResult ProcessBeforeAddComment(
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

            // Part 9 5.5.6: comments are added to event occurrences identified by the EventId,
            // including one whose EventId was superseded by a later state change.
            if (ResolveEventId(eventId) is not { IsLive: true })
            {
                return StatusCodes.BadEventIdUnknown;
            }

            if (OnAddComment != null)
            {
                try
                {
                    return OnAddComment(context, this, eventId, comment);
                }
                catch (Exception e)
                {
                    return ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Unexpected error adding a comment to a Condition.");
                }
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the Enable method.
        /// </summary>
        protected virtual ServiceResult OnEnableCalled(
            ISystemContext context,
            MethodState method)
        {
            ServiceResult error = ProcessBeforeEnableDisable(context, true);

            if (ServiceResult.IsGood(error))
            {
                Dictionary<string, ConditionState> branches = GetBranches();

                // Enable all branches
                foreach (ConditionState branch in branches.Values)
                {
                    branch.OnEnableCalled(context, method);
                }

                UpdateStateAfterEnable(context);
            }

            if (AreEventsMonitored)
            {
                // report a state change event.
                if (ServiceResult.IsGood(error))
                {
                    ReportStateChange(context, false);
                }

                // raise the audit event.
                var e = new AuditConditionEnableEventState(null);

                var info = new TranslationInfo(
                    "AuditConditionEnable",
                    "en-US",
                    "The Enable method was called.");

                e.Initialize(
                    context,
                    this,
                    EventSeverity.Low,
                    new LocalizedText(info),
                    ServiceResult.IsGood(error),
                    DateTime.UtcNow);

                e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                e.SetChildValue(context, BrowseNames.SourceName, "Method/Enable", false);
                e.SetChildValue(context, BrowseNames.MethodId, method.NodeId, false);

                ReportEvent(context, e);
            }

            return error;
        }

        /// <summary>
        /// Handles the Disable method.
        /// </summary>
        protected virtual ServiceResult OnDisableCalled(
            ISystemContext context,
            MethodState method)
        {
            // check that method can be called.
            ServiceResult error = ProcessBeforeEnableDisable(context, false);

            if (ServiceResult.IsGood(error))
            {
                Dictionary<string, ConditionState> branches = GetBranches();

                foreach (ConditionState branch in branches.Values)
                {
                    branch.OnDisableCalled(context, method);
                }

                UpdateStateAfterDisable(context);
            }

            // raise the audit event.
            if (AreEventsMonitored)
            {
                // report a state change event.
                if (ServiceResult.IsGood(error))
                {
                    ReportStateChange(context, true);
                }

                // raise the audit event.
                var e = new AuditConditionEnableEventState(null);

                var info = new TranslationInfo(
                    "AuditConditionEnable",
                    "en-US",
                    "The Disable method was called.");

                e.Initialize(
                    context,
                    this,
                    EventSeverity.Low,
                    new LocalizedText(info),
                    ServiceResult.IsGood(error),
                    DateTime.UtcNow);

                e.SetChildValue(context, BrowseNames.SourceNode, NodeId, false);
                e.SetChildValue(context, BrowseNames.SourceName, "Method/Disable", false);
                e.SetChildValue(context, BrowseNames.MethodId, method.NodeId, false);

                ReportEvent(context, e);
            }

            return error;
        }

        /// <summary>
        /// Does any processing before a condition is enabled or disabled.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="enabling">True if the condition is being enabled.</param>
        protected virtual ServiceResult ProcessBeforeEnableDisable(
            ISystemContext context,
            bool enabling)
        {
            if (enabling && EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                return StatusCodes.BadConditionAlreadyEnabled;
            }

            if (!enabling && !EnabledState!.Id!.Value)
            {
                return StatusCodes.BadConditionAlreadyDisabled;
            }

            if (OnEnableDisable != null)
            {
                try
                {
                    return OnEnableDisable(context, this, enabling);
                }
                catch (Exception e)
                {
                    return ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Unexpected error enabling or disabling a Condition.");
                }
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Evaluates and updates the Retain state when the condition is enabled.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <remarks>
        /// This method is called by UpdateStateAfterEnable to determine the Retain value.
        /// The default implementation calls UpdateRetainState() which uses GetRetainState().
        /// Derived classes can override this method to provide custom logic for determining
        /// the Retain value when the condition is enabled.
        /// </remarks>
        protected virtual void EvaluateRetainStateOnEnable(ISystemContext context)
        {
            UpdateRetainState();
        }

        /// <summary>
        /// Updates the condition state after enabling.
        /// </summary>
        /// <param name="context">The system context.</param>
        protected virtual void UpdateStateAfterEnable(ISystemContext context)
        {
            var state = new TranslationInfo(
                "ConditionStateEnabled",
                "en-US",
                ConditionStateNames.Enabled);

            TwoStateVariableState enabledState = EnabledState!; // condition states always have EnabledState after construction
            enabledState.Value = new LocalizedText(state);
            enabledState.Id!.Value = true;

            enabledState.TransitionTime?.Value = DateTime.UtcNow;

            EvaluateRetainStateOnEnable(context);

            UpdateEffectiveState(context);
        }

        /// <summary>
        /// Updates the condition state after disabling.
        /// </summary>
        /// <param name="context">The system context.</param>
        protected virtual void UpdateStateAfterDisable(ISystemContext context)
        {
            var state = new TranslationInfo(
                "ConditionStateDisabled",
                "en-US",
                ConditionStateNames.Disabled);

            Retain!.Value = false; // ConditionState.Initialize creates Retain
            TwoStateVariableState enabledState = EnabledState!; // condition states always have EnabledState after construction
            enabledState.Value = new LocalizedText(state);
            enabledState.Id!.Value = false;

            enabledState.TransitionTime?.Value = DateTime.UtcNow;

            UpdateEffectiveState(context);
        }

        /// <summary>
        /// Determines if this event is a branch
        /// </summary>
        /// <returns>true if branch</returns>
        protected bool IsBranch()
        {
            return !BranchId!.Value.IsNull; // ConditionState.Initialize creates BranchId
        }

        /// <summary>
        /// Records the EventId of a reported state change of this condition.
        /// </summary>
        /// <remarks>
        /// See <see cref="NodeState.ReportEvent"/> for callback behavior and propagation through multiple paths.
        /// </remarks>
        public override void ReportEvent(ISystemContext context, IFilterTarget e)
        {
            RecordReportedEvent(e);
            base.ReportEvent(context, e);
        }

        /// <summary>
        /// Records the EventId of a reported state change of this condition.
        /// </summary>
        /// <remarks>
        /// This method does not invoke overrides of <see cref="ReportEvent"/>. A subclass that
        /// customizes synchronous event reporting must also override this method to apply that
        /// customization to asynchronous calls.
        /// See <see cref="NodeState.ReportEventAsync"/> for callback behavior and propagation through multiple paths.
        /// </remarks>
        public override ValueTask ReportEventAsync(
            ISystemContext context,
            IFilterTarget e,
            CancellationToken cancellationToken = default)
        {
            RecordReportedEvent(e);
            return base.ReportEventAsync(context, e, cancellationToken);
        }

        /// <summary>
        /// Captures condition method identity and counters alongside snapshot attributes.
        /// </summary>
        /// <remarks>
        /// The caller must serialize snapshot initialization with condition mutation.
        /// Publication may occur after releasing that serialization gate.
        /// </remarks>
        /// <returns>
        /// The current EventId, and the acknowledgement and confirmation state it was captured with first.
        /// </returns>
        internal (ByteString EventId, ReportedConditionEvent Event) CaptureReportedEvent()
        {
            ByteString currentEventId = EventId is { } eventId ? eventId.Value : default;
            ReportedConditionEvent state = CaptureMethodState();
            lock (GetRootCondition().m_reportedEventIdsLock)
            {
                if (m_currentEvent == null || m_currentEventId != currentEventId)
                {
                    // an EventId stands for the state it was captured with first, also until it is published.
                    m_currentEventId = currentEventId;
                    m_currentEvent = state;
                }
                return (currentEventId, m_currentEvent);
            }
        }

        /// <summary>
        /// Gets the acknowledgement and confirmation state as it is now, whatever the current EventId stands for.
        /// </summary>
        private ReportedConditionEvent CaptureMethodState()
        {
            var acknowledgeable = this as AcknowledgeableConditionState;
            return new ReportedConditionEvent(
                this, false, false, m_acknowledgeCount, m_confirmCount,
                acknowledgeable?.AckedState?.Id?.Value == true,
                acknowledgeable?.ConfirmedState?.Id?.Value == true,
                m_occurrence);
        }

        /// <summary>
        /// Resolves the trunk or branch whose state an EventId identifies.
        /// </summary>
        /// <remarks>
        /// Part 9 5.5.6/5.7.3/5.7.4: an EventId identifies the state of the condition (or
        /// of a branch) reported with that event notification. The EventId stays valid
        /// after a later state change reported a new EventId, so superseded EventIds are
        /// resolved through the EventIds recently reported by the condition and its branches.
        /// </remarks>
        /// <param name="eventId">The EventId passed to a condition method.</param>
        /// <returns>The reported event, or null if the EventId is not known.</returns>
        private protected ReportedConditionEvent? ResolveEventId(ByteString eventId)
        {
            ConditionState root = GetRootCondition();

            ConditionState? current = GetEventByEventId(eventId);
            if (current != null)
            {
                // remember the state as it is before the method changes it, so the
                // EventId still refers to it once a later state change supersedes it.
                // The EventId of a state that a branch keeps stays with the branch.
                root.RecordCurrentEventId(current);
                return new ReportedConditionEvent(current, true, true, 0, 0);
            }

            return FindReportedEvent(eventId);
        }

        /// <summary>
        /// Finds the record of an EventId that the condition or one of its branches reported.
        /// </summary>
        private ReportedConditionEvent? FindReportedEvent(ByteString eventId)
        {
            ConditionState root = GetRootCondition();
            ReportedConditionEvent? reported;
            lock (root.m_reportedEventIdsLock)
            {
                if (root.m_reportedEventIds == null ||
                    !root.m_reportedEventIds.TryGetValue(eventId, out reported))
                {
                    return null;
                }
            }

            bool isLive = ReferenceEquals(reported.Owner, root) || ReferenceEquals(reported.Owner, this);
            return reported with { IsCurrent = false, IsLive = isLive || root.IsLiveBranch(reported.Owner) };
        }

        /// <summary>
        /// Returns the condition that owns the branch table: the trunk for a branch, else this condition.
        /// </summary>
        private ConditionState GetRootCondition()
        {
            return BranchId is { Value.IsNull: false } && Parent is ConditionState trunk ? trunk : this;
        }

        /// <summary>
        /// Records the EventId of a reported event of this condition.
        /// </summary>
        private void RecordReportedEvent(IFilterTarget e)
        {
            if (e is InstanceStateSnapshot snapshot &&
                ReferenceEquals(snapshot.Handle, this) &&
                snapshot.ConditionEvent is { } captured &&
                ReferenceEquals(captured.Owner, this))
            {
                GetRootCondition().RecordEventId(snapshot.ConditionEventId, captured);
            }
            else if (ReferenceEquals(e, this))
            {
                GetRootCondition().RecordCurrentEventId(this);
            }
        }

        /// <summary>
        /// Lets the EventIds of the state that ends identify the branch that keeps this state. The EventIds
        /// of earlier states, which ended when the condition became unacknowledged again, stay as they are.
        /// An event of the ended state that is published later is registered for the branch as well.
        /// </summary>
        private void TransferReportedEventIds(ConditionState branch)
        {
            RecordCurrentEventId(this);
            ReportedConditionEvent current = CaptureMethodState();
            ReportedConditionEvent branched = branch.CaptureMethodState();

            lock (m_reportedEventIdsLock)
            {
                ConditionOccurrence ended = m_occurrence;
                ended.Ended = current;
                ended.Branched = branched;
                branch.KeptOccurrence = ended;
                m_occurrence = new ConditionOccurrence();

                if (m_reportedEventIds == null || m_reportedEventIdOrder == null)
                {
                    return;
                }

                List<ByteString> eventIds = m_reportedEventIdOrder;
                m_reportedEventIdOrder = [];
                foreach (ByteString eventId in eventIds)
                {
                    // the current EventId is the one of an earlier occurrence if the new one was not reported.
                    ReportedConditionEvent reported = m_reportedEventIds[eventId];
                    if (ReferenceEquals(reported.Occurrence, ended))
                    {
                        m_reportedEventIds[eventId] = reported.MoveToBranch(ended);
                        TrackEventId(branch, eventId);
                    }
                    else
                    {
                        TrackEventId(this, eventId);
                    }
                }
            }
        }

        /// <summary>
        /// Remembers the owner of its current EventId, together with the number of times the owner
        /// was acknowledged and confirmed when the EventId was captured. Keeps the first record.
        /// </summary>
        private void RecordCurrentEventId(ConditionState owner)
        {
            var (eventId, reported) = owner.CaptureReportedEvent();
            RecordEventId(eventId, reported);
        }

        /// <summary>
        /// Lets an EventId identify this condition after Acknowledge or Confirm changed it. The current
        /// EventId of the condition may be registered for the branch that keeps the state.
        /// </summary>
        private protected void RecordMethodTarget(ByteString eventId)
        {
            ConditionState root = GetRootCondition();
            ReportedConditionEvent changed = CaptureMethodState();
            lock (root.m_reportedEventIdsLock)
            {
                if (root.m_reportedEventIds != null &&
                    root.m_reportedEventIds.TryGetValue(eventId, out ReportedConditionEvent? existing) &&
                    !ReferenceEquals(existing.Owner, this))
                {
                    // what the event reported as acknowledged or confirmed stays so.
                    ReportedConditionEvent target = changed with
                    {
                        WasAcknowledged = changed.WasAcknowledged || existing.WasAcknowledged,
                        WasConfirmed = changed.WasConfirmed || existing.WasConfirmed
                    };
                    if (existing.EndedOccurrence is { } ended)
                    {
                        // an event that was captured before the branch was created may be published much later.
                        target = ended.SetMethodTarget(eventId, target, existing.Redirect);
                    }
                    root.m_reportedEventIds[eventId] = target;
                    UntrackEventId(existing.Owner, eventId);
                    root.TrackEventId(this, eventId);
                }
            }
        }

        /// <summary>
        /// Registers captured condition method state without reading mutable owner attributes.
        /// </summary>
        /// <param name="eventId">The captured event identifier.</param>
        /// <param name="reported">The captured acknowledgement and confirmation state.</param>
        private void RecordEventId(ByteString eventId, ReportedConditionEvent reported)
        {
            if (eventId.IsEmpty)
            {
                return;
            }

            lock (m_reportedEventIdsLock)
            {
                while (reported.Occurrence is { } occurrence &&
                    occurrence.TryGetMethodTarget(eventId, out ReportedConditionEvent? target))
                {
                    // the event was captured before a method that used its EventId changed the condition.
                    if (target == null)
                    {
                        // the EventId was forgotten together with the state that the method changed.
                        return;
                    }
                    reported = target;
                }
                if (ReferenceEquals(reported.Owner, this) && reported.Occurrence is { Branched: not null } ended)
                {
                    // the event was captured before its state became a branch.
                    reported = reported.MoveToBranch(ended);
                }

                m_reportedEventIds ??= [];
                if (!m_reportedEventIds.TryAdd(eventId, reported))
                {
                    return;
                }

                TrackEventId(reported.Owner, eventId);
            }

            if (!ReferenceEquals(reported.Owner, this) && !IsLiveBranch(reported.Owner))
            {
                TrimRemovedBranches(reported.Owner);
            }
        }

        /// <summary>
        /// Tells if a branch is in the branch table.
        /// </summary>
        private bool IsLiveBranch(ConditionState branch)
        {
            lock (m_branchesLock)
            {
                return m_branches != null && m_branches.ContainsValue(branch);
            }
        }

        /// <summary>
        /// Counts an EventId for its owner and forgets the oldest ones of this owner above the limit. The events
        /// of the condition and of other branches never displace the EventIds of a branch, and vice versa. A current
        /// EventId is never forgotten, whatever is published late: the next branch may copy it.
        /// Called on the condition that owns the branch table. Caller holds the EventId lock.
        /// </summary>
        private void TrackEventId(ConditionState owner, ByteString eventId)
        {
            if (owner.m_reportedEventIdOrder == null)
            {
                owner.m_reportedEventIdOrder = [];
                if (!ReferenceEquals(owner, this))
                {
                    (m_reportingBranches ??= []).Add(owner);
                }
            }

            List<ByteString> eventIds = owner.m_reportedEventIdOrder;
            eventIds.Add(eventId);
            while (eventIds.Count > kMaxReportedEventIds && ForgetOldestEventId(eventIds, owner.m_currentEventId))
            {
            }
        }

        /// <summary>
        /// Forgets the oldest EventId that is not current. A current EventId keeps its place, so it is the next
        /// one to be forgotten once it is superseded. Caller holds the EventId lock.
        /// </summary>
        /// <param name="eventIds">The EventIds of an owner, the oldest first.</param>
        /// <param name="ownerEventId">The current EventId of the owner, or null if it may be forgotten.</param>
        /// <returns>False if there is no EventId to forget.</returns>
        private bool ForgetOldestEventId(List<ByteString> eventIds, ByteString ownerEventId = default)
        {
            for (int ii = 0; ii < eventIds.Count; ii++)
            {
                ByteString oldest = eventIds[ii];
                if (oldest != m_currentEventId && (ownerEventId.IsNull || oldest != ownerEventId))
                {
                    eventIds.RemoveAt(ii);
                    m_reportedEventIds!.Remove(oldest);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Stops counting an EventId for its owner. Caller holds the EventId lock.
        /// </summary>
        private static void UntrackEventId(ConditionState owner, ByteString eventId)
        {
            owner.m_reportedEventIdOrder?.Remove(eventId);
        }

        /// <summary>
        /// Limits the EventIds kept for all removed branches together. They only tell that a state was already
        /// acknowledged or confirmed.
        /// </summary>
        /// <param name="removed">The branch removed last, which is forgotten last, or null.</param>
        private void TrimRemovedBranches(ConditionState? removed = null)
        {
            // keep the branches lock, so a new branch does not count as removed. Always take it before the
            // EventId lock.
            lock (m_branchesLock)
            {
                lock (m_reportedEventIdsLock)
                {
                    if (m_reportingBranches == null)
                    {
                        return;
                    }
                    if (removed != null && m_reportingBranches.Remove(removed))
                    {
                        m_reportingBranches.Add(removed);
                    }

                    var live = new HashSet<ConditionState>(m_branches?.Values ?? Enumerable.Empty<ConditionState>());
                    List<ConditionState> branches = m_reportingBranches.FindAll(branch => !live.Contains(branch));
                    int excess = branches.Sum(branch => branch.m_reportedEventIdOrder!.Count) - kMaxReportedEventIds;
                    foreach (ConditionState branch in branches)
                    {
                        List<ByteString> eventIds = branch.m_reportedEventIdOrder!;
                        while (excess > 0 && ForgetOldestEventId(eventIds))
                        {
                            excess--;
                        }
                        if (eventIds.Count == 0)
                        {
                            branch.m_reportedEventIdOrder = null;
                            m_reportingBranches.Remove(branch);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Removes a branch from the branch table, whatever EventId it is keyed by.
        /// </summary>
        /// <param name="branch">The branch to remove.</param>
        /// <remarks>
        /// The caller reports the last event of the branch, with Retain false, if the branch was still retained.
        /// </remarks>
        public void RemoveBranch(ConditionState branch)
        {
            lock (m_branchesLock)
            {
                RemoveBranchEntry(branch);
            }
            TrimRemovedBranches(branch);
        }

        /// <summary>
        /// Keys a branch by its current EventId, whatever EventId it was keyed by before.
        /// </summary>
        private protected void RekeyBranch(ConditionState branch)
        {
            string newKey = branch.EventId!.Value.ToHexString(); // ConditionState.Initialize creates EventId

            lock (m_branchesLock)
            {
                RemoveBranchEntry(branch);
                (m_branches ??= [])[newKey] = branch;
            }
        }

        /// <summary>
        /// Re-keys a branch by its current EventId if it is in the branch table.
        /// </summary>
        private void RekeyBranchIfPresent(ConditionState branch)
        {
            string newKey = branch.EventId!.Value.ToHexString(); // ConditionState.Initialize creates EventId

            lock (m_branchesLock)
            {
                if (RemoveBranchEntry(branch))
                {
                    m_branches![newKey] = branch;
                }
            }
        }

        /// <summary>
        /// Removes every branch table entry of the branch. Caller holds the branches lock.
        /// </summary>
        /// <returns>True if the branch had an entry.</returns>
        private bool RemoveBranchEntry(ConditionState branch)
        {
            if (m_branches == null)
            {
                return false;
            }

            List<string>? keys = null;
            foreach (KeyValuePair<string, ConditionState> entry in m_branches)
            {
                if (ReferenceEquals(entry.Value, branch))
                {
                    (keys ??= []).Add(entry.Key);
                }
            }

            if (keys == null)
            {
                return false;
            }

            foreach (string key in keys)
            {
                m_branches.Remove(key);
            }

            return true;
        }

        /// <summary>
        /// A reported EventId of the condition or one of its branches.
        /// </summary>
        /// <param name="Owner">The trunk or branch that reported the EventId.</param>
        /// <param name="IsCurrent">True if the EventId is the current EventId of the owner.</param>
        /// <param name="IsLive">True if the owner is the condition or one of its current branches.</param>
        /// <param name="AcknowledgeCount">The acknowledgements of the owner when the EventId was reported.</param>
        /// <param name="ConfirmCount">The confirmations of the owner when the EventId was reported.</param>
        /// <param name="WasAcknowledged">Whether the captured state was already acknowledged.</param>
        /// <param name="WasConfirmed">Whether the captured state was already confirmed.</param>
        /// <param name="Occurrence">The occurrence of the owner that the EventId was reported for.</param>
        /// <param name="EndedOccurrence">The occurrence of the condition that the owner, a branch, keeps.</param>
        /// <param name="Redirect">What Acknowledge or Confirm used the EventId for last, if it was redirected.</param>
        internal sealed record class ReportedConditionEvent(
            ConditionState Owner,
            bool IsCurrent,
            bool IsLive,
            uint AcknowledgeCount,
            uint ConfirmCount,
            bool WasAcknowledged = false,
            bool WasConfirmed = false,
            ConditionOccurrence? Occurrence = null,
            ConditionOccurrence? EndedOccurrence = null,
            MethodTarget? Redirect = null)
        {
            /// <summary>
            /// True if the captured state was acknowledged or the owner was acknowledged after capture.
            /// </summary>
            public bool AcknowledgedSince =>
                WasAcknowledged || (!IsCurrent && Owner.m_acknowledgeCount != AcknowledgeCount);

            /// <summary>
            /// True if the captured state was confirmed or the owner was confirmed after capture.
            /// </summary>
            public bool ConfirmedSince =>
                WasConfirmed || (!IsCurrent && Owner.m_confirmCount != ConfirmCount);

            /// <summary>
            /// Moves the EventId to the branch that keeps its state, together with what was acknowledged and
            /// confirmed for the EventId until the branch was created.
            /// </summary>
            /// <param name="ended">The occurrence that the branch keeps.</param>
            public ReportedConditionEvent MoveToBranch(ConditionOccurrence ended)
            {
                return ended.Branched! with
                {
                    WasAcknowledged = WasAcknowledged || AcknowledgeCount != ended.Ended!.AcknowledgeCount,
                    WasConfirmed = WasConfirmed || ConfirmCount != ended.Ended!.ConfirmCount,
                    EndedOccurrence = ended,
                    Redirect = Redirect
                };
            }
        }

        /// <summary>
        /// An occurrence of a condition. The events captured for it refer to it, so an event that is published
        /// later finds the branch that keeps the occurrence.
        /// </summary>
        internal sealed class ConditionOccurrence
        {
            /// <summary>
            /// The state of the condition when the branch was created, or null without a branch.
            /// </summary>
            public ReportedConditionEvent? Ended { get; set; }

            /// <summary>
            /// The state of the branch when it was created, or null without a branch.
            /// </summary>
            public ReportedConditionEvent? Branched
            {
                get => m_branched;
                set
                {
                    m_branched = value;
                    HasBranch.Value = value != null;
                }
            }

            /// <summary>
            /// Tells if a branch keeps this occurrence, also after the occurrence itself is gone.
            /// </summary>
            public StrongBox<bool> HasBranch { get; } = new();

            /// <summary>
            /// Remembers that Acknowledge or Confirm used an EventId of this occurrence for the condition,
            /// after the branch was created. This can only be the EventId that was current at that time.
            /// </summary>
            /// <param name="eventId">The EventId that the method used.</param>
            /// <param name="target">The state that the method changed.</param>
            /// <param name="redirect">
            /// The redirect that led to this occurrence, or null. All occurrences that the EventId was used for
            /// share it, so none of them depends on the branch of a later one.
            /// </param>
            /// <returns>The target together with its redirect.</returns>
            public ReportedConditionEvent SetMethodTarget(
                ByteString eventId,
                ReportedConditionEvent target,
                MethodTarget? redirect)
            {
                m_methodTarget = redirect ?? new MethodTarget(eventId);
                m_methodTarget.Set(target);
                return target with { Redirect = m_methodTarget };
            }

            /// <summary>
            /// Gets what Acknowledge or Confirm used the EventId for.
            /// </summary>
            /// <param name="eventId">The EventId of an event captured for this occurrence.</param>
            /// <param name="target">The state that the method changed, or null if it is forgotten.</param>
            /// <returns>True if a method used the EventId for the condition.</returns>
            public bool TryGetMethodTarget(ByteString eventId, out ReportedConditionEvent? target)
            {
                if (m_methodTarget == null || m_methodTarget.EventId != eventId)
                {
                    target = null;
                    return false;
                }
                target = m_methodTarget.Get();
                return true;
            }

            private ReportedConditionEvent? m_branched;
            private MethodTarget? m_methodTarget;
        }

        /// <summary>
        /// The state that Acknowledge or Confirm changed last with an EventId of an ended occurrence.
        /// </summary>
        /// <remarks>
        /// The occurrence of the target is referenced weakly. Otherwise an EventId of an old branch keeps all
        /// later occurrences alive, and with them the branches that were removed since. The condition keeps its
        /// current occurrence, and each branch the one it was created for, see <see cref="KeptOccurrence"/>.
        /// </remarks>
        internal sealed class MethodTarget
        {
            /// <summary>
            /// Creates the redirect of an EventId.
            /// </summary>
            public MethodTarget(ByteString eventId)
            {
                EventId = eventId;
            }

            /// <summary>
            /// The EventId that the method used.
            /// </summary>
            public ByteString EventId { get; }

            /// <summary>
            /// Sets the state that the method changed.
            /// </summary>
            public void Set(ReportedConditionEvent target)
            {
                m_target = target with { Occurrence = null };
                m_occurrence = new WeakReference<ConditionOccurrence>(target.Occurrence!);
                m_hasBranch = target.Occurrence!.HasBranch;
            }

            /// <summary>
            /// Gets the state that the method changed, or null if it is forgotten together with its branch.
            /// </summary>
            public ReportedConditionEvent? Get()
            {
                if (m_occurrence!.TryGetTarget(out ConditionOccurrence? occurrence))
                {
                    return m_target! with { Occurrence = occurrence, Redirect = this };
                }

                // an occurrence that ended without a branch stays with the condition.
                return m_hasBranch!.Value ? null : m_target! with { Redirect = this };
            }

            private ReportedConditionEvent? m_target;
            private WeakReference<ConditionOccurrence>? m_occurrence;
            private StrongBox<bool>? m_hasBranch;
        }

        /// <summary>
        /// The occurrence of the condition that this branch was created for, or null for the condition itself.
        /// It lives as long as the branch, whatever EventIds of the branch are forgotten.
        /// </summary>
        internal ConditionOccurrence? KeptOccurrence { get; private set; }

        /// <summary>
        /// Branches
        /// </summary>
        protected Dictionary<string, ConditionState>? m_branches;

        /// <summary>
        /// Lock protecting all access to <see cref="m_branches"/>.
        /// </summary>
        protected readonly Lock m_branchesLock = new();

        /// <summary>
        /// The number of times this condition was acknowledged.
        /// </summary>
        private protected uint m_acknowledgeCount;

        /// <summary>
        /// The current occurrence of this condition, see <see cref="BeginOccurrence"/>.
        /// </summary>
        private protected ConditionOccurrence m_occurrence = new();

        /// <summary>
        /// The number of times this condition was confirmed.
        /// </summary>
        private protected uint m_confirmCount;

        /// <summary>
        /// The EventIds kept for the condition, for each of its branches, and for all removed branches together.
        /// </summary>
        private const int kMaxReportedEventIds = 64;
        private readonly Lock m_reportedEventIdsLock = new();
        private Dictionary<ByteString, ReportedConditionEvent>? m_reportedEventIds;
        private List<ByteString>? m_reportedEventIdOrder;
        private List<ConditionState>? m_reportingBranches;

        /// <summary>
        /// The EventId when the condition was captured last, and the state that was captured with it first.
        /// Guarded by the EventId lock of the root condition.
        /// </summary>
        private ByteString m_currentEventId;
        private ReportedConditionEvent? m_currentEvent;
        private PropertyState<bool>? m_supportsFilteredRetain;
    }

    /// <summary>
    /// Used to receive notifications when a condition is enabled or disabled.
    /// </summary>
    /// <param name="context">The current system context.</param>
    /// <param name="condition">The condition that raised the event.</param>
    /// <param name="enabling">True if the condition is moving/has moved to the Enabled state.</param>
    public delegate ServiceResult ConditionEnableEventHandler(
        ISystemContext context,
        ConditionState condition,
        bool enabling);

    /// <summary>
    /// Used to receive notifications when a comment is added.
    /// </summary>
    /// <param name="context">The current system context.</param>
    /// <param name="condition">The condition that raised the event.</param>
    /// <param name="eventId">The identifier for the event which is the target for the comment.</param>
    /// <param name="comment">The comment.</param>
    public delegate ServiceResult ConditionAddCommentEventHandler(
        ISystemContext context,
        ConditionState condition,
        ByteString eventId,
        LocalizedText comment);
}
