// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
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
            BindDefaultMethods(created: true);
        }

        /// <summary>
        /// Binds the standard methods the condition has. It is no part of the life cycle of the node: it runs again
        /// for methods that were added later, without the initialization a derived class does in
        /// <see cref="OnAfterCreate"/>.
        /// </summary>
        /// <param name="created">
        /// Whether the condition was just created. Otherwise it keeps the handlers of the application.
        /// </param>
        private protected virtual void BindDefaultMethods(bool created)
        {
            BindDefault(Enable, method => method.OnCall = BindMethod(OnEnableCalled));

            BindDefault(Disable, method => method.OnCall = BindMethod(OnDisableCalled));

            BindDefault(AddComment, method => method.OnCall = (c, m, objectId, eventId, comment) =>
                new ValueTask<AddCommentMethodStateResult>(
                    OnAddCommentCalled(c.SystemContext, m, objectId, eventId, comment)));
        }

        /// <summary>
        /// Binds the methods of children that were added after the condition was created.
        /// </summary>
        internal void BindAddedMethods()
        {
            BindDefaultMethods(created: false);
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
        /// its children carries it. <see cref="CreateBranch(ISystemContext, NodeId, DateTimeUtc)"/>
        /// copies it explicitly, so branches inherit the parent's setting.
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
                    enabledState.EffectiveTransitionTime.Value = UtcNow;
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
            using TransitionScope transition = EnterTransition(context);
            if (enabled)
            {
                UpdateStateAfterEnable(context);
            }
            else
            {
                UpdateStateAfterDisable(context);
            }

            EnabledState!.Timestamp = UtcNow; // condition states always have EnabledState after construction
            NotifyStateChange(context);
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
            await ChangeAsync(
                context,
                () =>
                {
                    if (enabled)
                    {
                        UpdateStateAfterEnable(context);
                    }
                    else
                    {
                        UpdateStateAfterDisable(context);
                    }

                    EnabledState!.Timestamp = UtcNow;
                    NotifyStateChange(context);
                },
                CancellationToken.None).ConfigureAwait(false);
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
            using TransitionScope transition = EnterTransition(context);
            ConditionVariableState<ushort> lastSeverity = LastSeverity!; // condition states always have LastSeverity after construction
            PropertyState<ushort> severityProp = Severity!; // condition states always have Severity after construction
            lastSeverity.Value = severityProp.Value;
            severityProp.Value = (ushort)severity;

            lastSeverity.SourceTimestamp?.Value = UtcNow;

            lastSeverity.Timestamp = UtcNow;
            severityProp.Timestamp = UtcNow;
            if (clearChangeMasks)
            {
                NotifyStateChange(context);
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
            await ChangeAsync(
                context,
                () => SetSeverity(context, severity, clearChangeMasks),
                CancellationToken.None).ConfigureAwait(false);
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
                using TransitionScope transition = EnterTransition(context);
                Comment.Value = comment;
                Comment.SourceTimestamp?.Value = UtcNow;

                ClientUserId?.Value = clientUserId;
            }
        }

        /// <summary>
        /// Creates a branch that keeps the current state of the condition, and reports it. Call it before the
        /// condition changes to its next state.
        /// </summary>
        /// <remarks>
        /// The EventIds of the current state identify the branch from now on, unless this state was already
        /// acknowledged. The condition gets another EventId, and reports it with its next event.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="branchId">The Desired Branch Id</param>
        /// <returns>The branch, or null if the condition does not support branches.</returns>
        public virtual ConditionState? CreateBranch(ISystemContext context, NodeId branchId)
        {
            return CreateBranch(context, branchId, default);
        }

        /// <summary>
        /// Creates a branch that keeps the current state of the condition, and reports it with the time of the
        /// change that ends the state.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="branchId">The Desired Branch Id</param>
        /// <param name="sourceTime">
        /// The time of the cause of the change. The current time replaces the default and a time before the last
        /// event of the condition.
        /// </param>
        /// <returns>The branch, or null if the condition does not support branches.</returns>
        public ConditionState? CreateBranch(ISystemContext context, NodeId branchId, DateTimeUtc sourceTime)
        {
            using TransitionScope transition = EnterTransition(context);
            ConditionState? branch = CreateUnreportedBranch(context, branchId);
            branch?.ReportStateChange(context, false, sourceTime);
            return branch;
        }

        /// <summary>
        /// Creates a branch with a new EventId from the current state, without reporting it.
        /// </summary>
        /// <remarks>
        /// The EventIds of the state that was not acknowledged yet identify the branch from now on, so a client
        /// that received them can still acknowledge that state for as long as the branch exists. EventIds of a
        /// state that another one replaced without a branch stay unusable. The trunk gets a new EventId in the
        /// same step: a method never finds an EventId of the branch on the trunk.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="branchId">The desired branch id.</param>
        /// <returns>The branch, or null if the type does not support branches.</returns>
        internal ConditionState? CreateUnreportedBranch(ISystemContext context, NodeId branchId)
        {
            ConditionState? branch = InitializeBranch(context, branchId);
            if (branch == null)
            {
                return null;
            }

            PropertyState<ByteString> trunkEventId = EventId!; // ConditionState.Initialize creates EventId
            branch.EventId!.Value = Uuid.NewUuid().ToByteString();
            (ByteString branchEventId, ReportedConditionEvent? reported) = branch.CaptureReportedEvent();
            lock (m_reportedEventIdsLock)
            {
                RecordEventId(this, trunkEventId.Value);
                AddBranch(branch);
                m_branchEventIds ??= [];
                m_branchEventIds[branchEventId] = reported;

                // The order only holds the EventIds that can be evicted.
                var order = new Queue<ByteString>();
                foreach (ByteString eventId in m_reportedEventIdOrder ?? order)
                {
                    ReportedConditionEvent entry = m_reportedEventIds![eventId];
                    if (ReferenceEquals(entry.Owner, this) && !entry.AcknowledgedSince && !entry.IsReplaced)
                    {
                        m_reportedEventIds.Remove(eventId);
                        m_branchEventIds[eventId] = reported;
                    }
                    else
                    {
                        order.Enqueue(eventId);
                    }
                }
                m_reportedEventIdOrder = order;
                trunkEventId.Value = Uuid.NewUuid().ToByteString();
            }
            return branch;
        }

        /// <summary>
        /// Returns whether a branch still exists.
        /// </summary>
        internal bool HasBranch(ConditionState branch)
        {
            lock (m_branchesLock)
            {
                return m_branches?.ContainsValue(branch) == true;
            }
        }

        /// <summary>
        /// Creates a branch instance that copies the current state.
        /// </summary>
        private ConditionState? InitializeBranch(ISystemContext context, NodeId branchId)
        {
            ConditionState? branch = CreateBranchInstance();
            if (branch != null)
            {
                branch.Initialize(context, this);
                branch.BranchId!.Value = branchId; // ConditionState.Initialize creates BranchId
                branch.AutoReportStateChanges = AutoReportStateChanges;
                branch.RetainStateProvider = RetainStateProvider;
                branch.TimeProvider = TimeProvider;
                // SupportsFilteredRetain is not an instance child, so Initialize does not
                // carry it over with the rest of the condition. Copy it here, otherwise
                // filtered retain would be silently off for every branch.
                CopySupportsFilteredRetain(context, branch);
            }
            return branch;
        }

        /// <summary>
        /// Adds a branch to the branch table under its current EventId.
        /// </summary>
        private void AddBranch(ConditionState branch)
        {
            string eventId = branch.EventId!.Value.ToHexString(); // ConditionState.Initialize creates EventId
            lock (m_branchesLock)
            {
                (m_branches ??= []).Add(eventId, branch);
            }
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

            var copy = PropertyState<bool>.With<VariantBuilder>(branch);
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

            lock (m_branchesLock)
            {
                if (m_branches == null)
                {
                    return;
                }

                // remove every entry of the branch, not only the one keyed by this EventId.
                if (m_branches.TryGetValue(key, out ConditionState? branch))
                {
                    RemoveBranchEntry(branch);
                    return;
                }

                foreach (ConditionState candidate in m_branches.Values)
                {
                    if (candidate.EventId!.Value == eventId) // ConditionState.Initialize creates EventId
                    {
                        RemoveBranchEntry(candidate);
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// Ends all branches: each one is reported a last time with Retain false (Part 9 5.5.2). The condition is
        /// reported too if only its branches retained it.
        /// </summary>
        /// <param name="context">The system context.</param>
        public void EndBranches(ISystemContext context)
        {
            using TransitionScope transition = EnterTransition(context);
            Dictionary<string, ConditionState> branches = GetBranches();
            if (branches.Count == 0)
            {
                return;
            }
            foreach (ConditionState branch in branches.Values)
            {
                RemoveBranch(branch);
                branch.Retain!.Value = false; // ConditionState.Initialize creates Retain
                branch.ReportStateChange(context, false);
            }

            bool wasRetained = Retain!.Value;
            UpdateRetainState();
            if (Retain.Value != wasRetained)
            {
                ReportStateChange(context, false);
                NotifyStateChange(context);
            }
        }

        /// <summary>
        /// Clear all branches for this event without reporting them, see <see cref="EndBranches"/>.
        /// </summary>
        public void ClearBranches()
        {
            lock (m_branchesLock)
            {
                m_branches?.Clear();
            }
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
        /// Reports the state change for the condition. The event is delivered after those of earlier changes, by
        /// this call unless another one delivers events of the condition at the moment.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="ignoreDisabledState">if set to <c>true</c> the event is reported event if the condition is in the disabled state.</param>
        protected void ReportStateChange(ISystemContext context, bool ignoreDisabledState)
        {
            ReportStateChange(context, ignoreDisabledState, default);
        }

        /// <summary>
        /// Reports the state change with the time of its cause.
        /// </summary>
        private void ReportStateChange(ISystemContext context, bool ignoreDisabledState, DateTimeUtc sourceTime)
        {
            using TransitionScope transition = EnterTransition(context);

            // check the disabled state.
            if (!ignoreDisabledState && !EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                return;
            }

            if (AutoReportStateChanges)
            {
                StartNewEvent(sourceTime);
                NotifyStateChange(context);

                // report a state change event.
                if (EventsMonitored())
                {
                    QueueEvent(context);
                    GetRootCondition().m_deliverEvents = true;
                }
            }
        }

        /// <summary>
        /// Changes the condition and reports its new state with one event. Use it for changes that depend on an
        /// input of the application, instead of setting the EventId and reporting the condition directly.
        /// </summary>
        /// <remarks>
        /// Methods of clients, timers and evaluations see and report the condition before or after the change,
        /// but never a part of it. The state-change handlers are notified and the event is delivered afterwards,
        /// after the events of earlier changes. If another call delivers events of the condition at the moment,
        /// it also delivers this one. An event that a sink rejects is delivered again with the next one.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="change">
        /// Changes the condition, for example its severity and message, and returns whether to report it. It runs
        /// while the condition is locked: it must not wait for anything, nor change another condition. A disabled
        /// condition is changed but not reported.
        /// </param>
        /// <param name="sourceTime">
        /// The time of the cause of the change. The current time replaces the default and a time before the last
        /// event of the condition.
        /// </param>
        /// <param name="cancellationToken">
        /// Cancels the call before the change; afterwards only the delivery of the event.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="change"/> is <c>null</c>.</exception>
        public async ValueTask ReportChangeAsync(
            ISystemContext context,
            Func<bool> change,
            DateTimeUtc sourceTime = default,
            CancellationToken cancellationToken = default)
        {
            if (change == null)
            {
                throw new ArgumentNullException(nameof(change));
            }
            cancellationToken.ThrowIfCancellationRequested();
            await ChangeAsync(
                context, () => ChangeAndQueueEvent(context, change, sourceTime), cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Does the same as <see cref="ReportChangeAsync"/>, but leaves the delivery of the event to the caller.
        /// </summary>
        internal async ValueTask QueueChangeAsync(ISystemContext context, Func<bool> change, DateTimeUtc sourceTime)
        {
            StateNotification notification = ChangeState(
                context, () => ChangeAndQueueEvent(context, change, sourceTime), out _);
            await notification.NotifyAsync(context).ConfigureAwait(false);
        }

        /// <summary>
        /// Changes the condition and queues its event. The caller is in a transition.
        /// </summary>
        private void ChangeAndQueueEvent(ISystemContext context, Func<bool> change, DateTimeUtc sourceTime)
        {
            bool report = change();
            if (report && EnabledState!.Id!.Value) // condition states always have EnabledState/Id after construction
            {
                UpdateRetainState();
                StartNewEvent(sourceTime);
                QueueEvent(context);
                GetRootCondition().m_deliverEvents = true;
            }
            NotifyStateChange(context);
        }

        /// <summary>
        /// Changes the condition in one transition, then awaits its state-change handlers and the delivery of the
        /// events the change queued.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="change">Changes the condition with its synchronous methods.</param>
        /// <param name="cancellationToken">Cancels the delivery of the events.</param>
        /// <param name="first">The children whose handlers are notified before the others.</param>
        private protected async ValueTask ChangeAsync(
            ISystemContext context,
            Action change,
            CancellationToken cancellationToken,
            params NodeState?[] first)
        {
            ConditionState root = GetRootCondition();
            StateNotification notification = ChangeState(context, change, out bool deliver);
            try
            {
                deliver |= await notification.NotifyAsync(context, first).ConfigureAwait(false);
            }
            finally
            {
                if (deliver)
                {
                    await root.DeliverEventsAsync(waitFor: 0, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Runs a change in one transition.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="change">Changes the condition with its synchronous methods.</param>
        /// <param name="deliver">Whether the caller has to deliver events after the notification.</param>
        /// <returns>The notification the caller has to run.</returns>
        private StateNotification ChangeState(ISystemContext context, Action change, out bool deliver)
        {
            ConditionState root = GetRootCondition();
            EnterTransition(context);
            try
            {
                change();
            }
            catch
            {
                root.LeaveTransition(out _).Fail();
                throw;
            }
            return root.LeaveTransition(out deliver);
        }

        /// <summary>
        /// Runs the handler of the application for a method and then the change of the method, and reports the
        /// result with one event. The state observers are notified after the event was captured, also of the
        /// changes the handler makes: what an observer changes in return belongs to a later event. Transitions of
        /// other threads run meanwhile, but once the handler changed the condition their notifications and events
        /// wait for the method, too: nobody gets a part of its change.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="handler">The handler, which runs without a lock; null stands for a good result.</param>
        /// <param name="change">Changes the condition, or null if the handler does.</param>
        /// <returns>The result of the handler or of the change.</returns>
        private protected ServiceResult ChangeByMethod(
            ISystemContext context, Func<ServiceResult?> handler, Func<ServiceResult>? change)
        {
            ConditionState root = GetRootCondition();
            (ConditionState? outer, bool outerChanged) = (t_handled, t_handlerChanged);
            lock (root.m_transitionLock)
            {
                root.m_handlers++;
            }
            (t_handled, t_handlerChanged) = (root, false);
            ServiceResult? result = null;
            try
            {
                using CallbackScope callback = root.BeginCallback();
                result = handler() ?? ServiceResult.Good;
            }
            finally
            {
                using (EnterTransition(context))
                {
                    root.m_handlers--;
                    if (t_handlerChanged)
                    {
                        root.m_changingHandlers--;
                    }
                    (t_handled, t_handlerChanged) = (outer, outerChanged);
                    if (result != null && change != null && !ServiceResult.IsBad(result))
                    {
                        result = change();
                    }
                    if (result != null && ServiceResult.IsGood(result))
                    {
                        ReportStateChange(context, false);
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Whether a method runs a handler of the application, whose changes are not reported yet. The caller holds
        /// the transition lock.
        /// </summary>
        private protected bool IsHandlerRunning => GetRootCondition().m_handlers > 0;

        /// <summary>
        /// Lets the EventId identify the current state after the condition got another EventId.
        /// </summary>
        internal void RecordEventId()
        {
            GetRootCondition().RecordEventId(this, EventId!.Value); // ConditionState.Initialize creates EventId
        }

        /// <summary>
        /// Lets no earlier EventId acknowledge or confirm the condition any more, because a state that needs
        /// attention replaced the one they identify. Call it in the change that sets the new state, see
        /// <see cref="ReportChangeAsync"/>, unless a branch keeps the replaced state. The evaluated alarms of the
        /// server library do so.
        /// </summary>
        public void ReplaceReportedState()
        {
            m_stateCount++;
        }

        /// <summary>
        /// Captures the current state as an event that is delivered after those of earlier changes. The caller is
        /// in the transition that changed the state and gave the condition its EventId.
        /// </summary>
        /// <param name="context">The context to report the event with.</param>
        internal void QueueEvent(ISystemContext context)
        {
            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(context, this);
            ConditionState root = GetRootCondition();
            (root.m_eventQueue ??= new ConditionEventQueue(root)).Enqueue(context, this, snapshot);
            root.m_changed ??= [];

            // The state can become a branch before the event is delivered: its EventId is known from now on.
            RecordReportedEvent(snapshot);
        }

        /// <summary>
        /// Whether captured events of the condition or its branches wait for their delivery.
        /// </summary>
        internal bool HasQueuedEvents => m_eventQueue?.HasEvents == true;

        /// <summary>
        /// Whether so many events wait for their delivery that a new one replaces another.
        /// </summary>
        internal bool HasFullEventQueue => m_eventQueue?.IsFull == true;

        /// <summary>
        /// Whether a state observer failed, so that events wait for another notification.
        /// </summary>
        internal bool HasFailedNotification => m_eventQueue?.HasFailedNotification == true;

        /// <summary>
        /// The number of the last captured event of the condition and its branches. The caller is in a transition.
        /// </summary>
        internal long LastQueuedEvent => m_eventQueue?.LastEvent ?? 0;

        /// <summary>
        /// Delivers the captured events of the condition and its branches in their order.
        /// </summary>
        /// <param name="waitFor">
        /// The event to wait for, see <see cref="LastQueuedEvent"/>, also for the notifications it waits for and for
        /// a delivery that is running; 0 to wait for nothing. A handler, state observer or event sink of the
        /// condition does not wait: they would wait for itself.
        /// </param>
        /// <param name="cancellationToken">Cancels the delivery.</param>
        /// <returns>
        /// The delivery of later events that goes on after the event to wait for, or null. It does not fail.
        /// </returns>
        internal ValueTask<Task?> DeliverEventsAsync(long waitFor, CancellationToken cancellationToken)
        {
            return m_eventQueue?.DeliverAsync(IsInCallback ? 0 : waitFor, cancellationToken) ?? default;
        }

        /// <summary>
        /// Leaves a notification or event of a state machine of the condition to the end of the transition: no
        /// sink runs while the condition is locked.
        /// </summary>
        /// <param name="delivery">Notifies the sinks. One runs at a time, in the order of the transitions.</param>
        /// <returns><c>false</c> if the caller is in no transition and delivers it itself.</returns>
        internal bool TryDeferDelivery(Action delivery)
        {
            ConditionState root = GetRootCondition();
            if (!root.m_transitionLock.IsHeldByCurrentThread)
            {
                return false;
            }
            (root.m_deliveries ??= new Queue<Action>()).Enqueue(delivery);
            return true;
        }

        /// <summary>
        /// Runs the deliveries that transitions left, one call at a time. The caller holds no lock.
        /// </summary>
        /// <returns>The first failure, or null.</returns>
        private Exception? RunDeferredDeliveries()
        {
            Exception? failure = null;
            while (true)
            {
                Action delivery;
                lock (m_transitionLock)
                {
                    if (m_deliveries!.Count == 0)
                    {
                        m_delivering = false;
                        return failure;
                    }
                    delivery = m_deliveries.Dequeue();
                }
                try
                {
                    using CallbackScope callback = BeginCallback();
                    delivery();
                }
                catch (Exception ex)
                {
                    // The other sinks still get theirs.
                    failure ??= ex;
                }
            }
        }

        /// <summary>
        /// Begins a call of a handler, a state observer or an event sink of the condition.
        /// </summary>
        internal CallbackScope BeginCallback()
        {
            var callback = new CallbackScope(GetRootCondition(), CurrentCallback);
            s_callback.Value = callback;
            return callback;
        }

        /// <summary>
        /// Whether a handler, a state observer or an event sink of the condition that still runs made this call.
        /// </summary>
        private bool IsInCallback
        {
            get
            {
                ConditionState root = GetRootCondition();
                // An outer callback can end before an inner one it did not wait for.
                CallbackScope? callback = s_callback.Value;
                while (callback != null && (callback.IsEnded || !ReferenceEquals(callback.Condition, root)))
                {
                    callback = callback.Outer;
                }
                return callback != null;
            }
        }

        /// <summary>
        /// The innermost running callback. Work that a callback started and did not wait for can outlive it.
        /// </summary>
        private static CallbackScope? CurrentCallback
        {
            get
            {
                CallbackScope? callback = s_callback.Value;
                while (callback is { IsEnded: true })
                {
                    callback = callback.Outer;
                }
                return callback;
            }
        }

        /// <summary>
        /// Begins a change of the condition or its branches. No other thread changes or captures their state
        /// until it ends, so an event never shows a part of a change.
        /// </summary>
        /// <remarks>
        /// Nothing is reported or notified in the meantime: see <see cref="NotifyStateChange"/>. Do not await or
        /// call the application within a transition. The exception are the callbacks of a state machine of the
        /// condition: a thread takes the lock of the condition before that of a machine, see
        /// <see cref="FiniteStateMachineState"/>.
        /// </remarks>
        /// <param name="context">The context for the notifications of the change.</param>
        /// <returns>Ends the transition, notifies the state observers and delivers the captured events.</returns>
        internal TransitionScope EnterTransition(ISystemContext context)
        {
            ConditionState root = GetRootCondition();
            root.m_transitionLock.Enter();
            root.m_transitionDepth++;
            return new TransitionScope(root, context);
        }

        /// <summary>
        /// Ends a transition.
        /// </summary>
        /// <param name="deliver">Whether the caller has to deliver events after the notification.</param>
        /// <returns>The notification the caller has to run: events wait for it.</returns>
        internal StateNotification LeaveTransition(out bool deliver)
        {
            deliver = false;
            bool deliverDeferred = false;
            StateNotification notification = default;
            if (--m_transitionDepth == 0)
            {
                if (m_deliveries is { Count: > 0 } && !m_delivering)
                {
                    m_delivering = deliverDeferred = true;
                }

                // A method whose handler changed something notifies and delivers after it captured its event.
                // The last of several such methods does it, also for the transitions of other threads.
                if (ReferenceEquals(t_handled, this))
                {
                    if (!t_handlerChanged && m_changed != null)
                    {
                        t_handlerChanged = true;
                        m_changingHandlers++;
                    }
                }
                else if (m_changingHandlers == 0)
                {
                    if (m_changed != null)
                    {
                        m_eventQueue ??= new ConditionEventQueue(this);
                        notification = new StateNotification(
                            this, m_eventQueue, m_changed, m_eventQueue.BeginNotification(m_changed));
                        m_changed = null;
                    }
                    (deliver, m_deliverEvents) = (m_deliverEvents, false);
                }
            }
            m_transitionLock.Exit();
            if (deliverDeferred && RunDeferredDeliveries() is { } failure)
            {
                notification = notification.WithFailure(failure);
            }
            return notification;
        }

        /// <summary>
        /// The notification of the state observers of a condition and its branches after a transition.
        /// </summary>
        /// <param name="root">The condition.</param>
        /// <param name="queue">The events of the condition.</param>
        /// <param name="changed">The condition and branches to notify.</param>
        /// <param name="number">The number of the notification in the queue.</param>
        /// <param name="failure">
        /// The failure of a sink of a state machine, which the caller gets after the notification, or null.
        /// </param>
        internal readonly struct StateNotification(
            ConditionState root,
            ConditionEventQueue queue,
            List<ConditionState> changed,
            long number,
            Exception? failure = null)
        {
            /// <summary>
            /// Adds the failure of a sink that ran before.
            /// </summary>
            public StateNotification WithFailure(Exception exception)
            {
                return new StateNotification(root, queue, changed, number, exception);
            }

            /// <summary>
            /// Notifies the observers.
            /// </summary>
            /// <returns>Whether the caller has to deliver events that waited for it.</returns>
            public bool Notify(ISystemContext context)
            {
                bool deliver = NotifyChanged(context);
                if (failure != null)
                {
                    if (deliver)
                    {
                        queue.Deliver();
                    }
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
                return deliver;
            }

            private bool NotifyChanged(ISystemContext context)
            {
                if (changed == null)
                {
                    return false;
                }
                try
                {
                    using CallbackScope callback = root.BeginCallback();
                    foreach (ConditionState condition in changed)
                    {
                        condition.ClearChangeMasks(context, includeChildren: true);
                    }
                }
                catch
                {
                    Fail();
                    throw;
                }
                return queue?.EndNotification(number, null) == true;
            }

            /// <summary>
            /// Notifies the observers and awaits them.
            /// </summary>
            /// <param name="context">The system context.</param>
            /// <param name="first">The nodes to notify before the others.</param>
            /// <returns>Whether the caller has to deliver events that waited for it.</returns>
            public async ValueTask<bool> NotifyAsync(ISystemContext context, params NodeState?[] first)
            {
                bool deliver = await NotifyChangedAsync(context, first).ConfigureAwait(false);
                if (failure != null)
                {
                    if (deliver)
                    {
                        await queue.DeliverAsync(0, CancellationToken.None).ConfigureAwait(false);
                    }
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
                return deliver;
            }

            private async ValueTask<bool> NotifyChangedAsync(ISystemContext context, NodeState?[] first)
            {
                if (changed == null)
                {
                    return false;
                }
                try
                {
                    using CallbackScope callback = root.BeginCallback();
                    foreach (NodeState? node in first)
                    {
                        if (node != null)
                        {
                            await node.ClearChangeMasksAsync(context, includeChildren: true, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    foreach (ConditionState condition in changed)
                    {
                        await condition.ClearChangeMasksAsync(context, includeChildren: true, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                catch
                {
                    Fail();
                    throw;
                }
                return queue?.EndNotification(number, null) == true;
            }

            /// <summary>
            /// Leaves the notification to the next transition.
            /// </summary>
            public void Fail()
            {
                if (changed != null)
                {
                    queue?.EndNotification(number, changed);
                }
            }
        }

        /// <summary>
        /// Notifies the state observers of the changed nodes, after the transition if one is in progress.
        /// </summary>
        /// <param name="context">The system context.</param>
        internal void NotifyStateChange(ISystemContext context)
        {
            ConditionState root = GetRootCondition();
            if (!root.m_transitionLock.IsHeldByCurrentThread)
            {
                ClearChangeMasks(context, includeChildren: true);
                return;
            }
            root.m_changed ??= [];
            if (!root.m_changed.Contains(this))
            {
                root.m_changed.Add(this);
            }
        }

        /// <summary>
        /// Whether the notification of a transition runs or waits for a method. The caller holds the transition
        /// lock.
        /// </summary>
        private protected bool IsNotificationPending
        {
            get
            {
                ConditionState root = GetRootCondition();
                return root.m_changed != null || root.m_eventQueue?.IsNotifying == true;
            }
        }

        /// <summary>
        /// The lock of <see cref="EnterTransition"/>, for a short access without notifications.
        /// </summary>
        internal Lock TransitionLock => GetRootCondition().m_transitionLock;

        /// <summary>
        /// Gets the clock for the times of the condition and its events.
        /// </summary>
        internal TimeProvider TimeProvider { get; private protected set; } = TimeProvider.System;

        /// <summary>
        /// Uses a clock unless the condition was given another one than that of the system before.
        /// </summary>
        internal void UseTimeProvider(TimeProvider timeProvider)
        {
            if (ReferenceEquals(TimeProvider, TimeProvider.System))
            {
                TimeProvider = timeProvider;
            }
        }

        /// <summary>
        /// The current time of the clock of the condition.
        /// </summary>
        private protected DateTimeUtc UtcNow => TimeProvider.GetUtcNow();

        /// <summary>
        /// Gives the condition the identity and the times of a new event.
        /// </summary>
        /// <param name="sourceTime">The time of the cause, or the default for the current time.</param>
        private void StartNewEvent(DateTimeUtc sourceTime)
        {
            PropertyState<ByteString> eventId = EventId!; // ConditionState.Initialize creates EventId
            PropertyState<DateTimeUtc> time = Time!; // ConditionState.Initialize creates Time

            // the superseded EventId keeps identifying the state it was reported for.
            ConditionState root = GetRootCondition();
            root.RecordEventId(this, eventId.Value);
            eventId.Value = Uuid.NewUuid().ToByteString();
            root.RecordEventId(this, eventId.Value);

            // the branch table is keyed by EventId: keep the entry of a branch in step
            // with its new EventId (e.g. after a comment on the branch).
            if (!ReferenceEquals(root, this))
            {
                root.RekeyBranchIfPresent(this);
            }

            // The Time of the events of a condition never goes back, also when the clock does or when the last
            // event has the later time of its cause.
            DateTimeUtc now = UtcNow;
            DateTimeUtc last = time.Value;
            time.Value = sourceTime != default && sourceTime >= last ? sourceTime : now >= last ? now : last;
            ReceiveTime!.Value = now; // ConditionState.Initialize creates ReceiveTime
        }

        /// <summary>
        /// Derives Retain again, for example after a change a <see cref="RetainStateProvider"/> looks at.
        /// </summary>
        internal void RefreshRetain()
        {
            UpdateRetainState();
        }

        /// <summary>
        /// Updates the effective state for the condition.
        /// </summary>
        /// <param name="context">The context.</param>
        protected virtual void UpdateEffectiveState(ISystemContext context)
        {
            // Condition states always have EnabledState after construction.
            SetEffectiveSubState(context, EnabledState!.Value, DateTime.MinValue);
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
            ServiceResult error = ProcessBeforeAddComment(context, eventId, comment);

            if (ServiceResult.IsGood(error))
            {
                // Part 9 5.5.6: the comment belongs to the event occurrence identified by
                // the EventId. A branch comment is applied (and reported) by the branch only.
                // The state can have changed or become a branch during the callback of the application.
                ConditionState? branch = null;
                using (EnterTransition(context))
                {
                    error = CheckAddComment(eventId);
                    if (ServiceResult.IsGood(error))
                    {
                        branch = GetBranch(eventId) ?? ResolveEventId(eventId)?.Owner;
                        if (branch == null || ReferenceEquals(branch, this))
                        {
                            branch = null;
                            SetComment(context, comment, GetCurrentUserId(context) ?? string.Empty);
                            if (EventsMonitored())
                            {
                                // report a state change event.
                                ReportStateChange(context, false);
                            }
                        }
                    }
                }
                if (branch != null)
                {
                    return branch.OnAddCommentCalled(context, method, objectId, eventId, comment);
                }
            }

            if (EventsMonitored())
            {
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
                    UtcNow.ToDateTime());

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
        /// Checks whether the condition takes a comment for an event.
        /// </summary>
        private StatusCode CheckAddComment(ByteString eventId)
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
            return ResolveEventId(eventId) is { IsLive: true } ? StatusCodes.Good : StatusCodes.BadEventIdUnknown;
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
            StatusCode check = CheckAddComment(eventId);
            if (StatusCode.IsBad(check))
            {
                return check;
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

                using (EnterTransition(context))
                {
                    UpdateStateAfterEnable(context);
                    if (AreEventsMonitored)
                    {
                        // report a state change event.
                        ReportStateChange(context, false);
                    }
                }
            }

            if (AreEventsMonitored)
            {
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
                    UtcNow.ToDateTime());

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

                using (EnterTransition(context))
                {
                    UpdateStateAfterDisable(context);
                    if (AreEventsMonitored)
                    {
                        // report a state change event.
                        ReportStateChange(context, true);
                    }
                }
            }

            if (AreEventsMonitored)
            {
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
                    UtcNow.ToDateTime());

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

            enabledState.TransitionTime?.Value = UtcNow;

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

            enabledState.TransitionTime?.Value = UtcNow;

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
        /// <returns>The captured EventId and acknowledgement and confirmation state.</returns>
        internal (ByteString EventId, ReportedConditionEvent Event) CaptureReportedEvent()
        {
            var acknowledgeable = this as AcknowledgeableConditionState;
            return (EventId is { } eventId ? eventId.Value : default, new ReportedConditionEvent(
                this, false, false, m_acknowledgeCount, m_confirmCount,
                acknowledgeable?.AckedState?.Id?.Value == true,
                acknowledgeable?.ConfirmedState?.Id?.Value == true,
                m_stateCount));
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

            ReportedConditionEvent? reported = null;
            lock (root.m_reportedEventIdsLock)
            {
                // Both lookups are one step: CreateUnreportedBranch moves EventIds from the trunk to a branch.
                ConditionState? current = GetEventByEventId(eventId);
                if (current != null)
                {
                    // remember the state as it is before the method changes it, so the
                    // EventId still refers to it once a later state change supersedes it.
                    root.RecordEventId(current, eventId);
                    return new ReportedConditionEvent(current, true, true, 0, 0);
                }

                if (root.m_reportedEventIds?.TryGetValue(eventId, out reported) != true &&
                    root.m_branchEventIds?.TryGetValue(eventId, out reported) != true)
                {
                    return null;
                }
            }

            bool isLive = ReferenceEquals(reported!.Owner, root) || ReferenceEquals(reported.Owner, this);
            if (!isLive)
            {
                lock (root.m_branchesLock)
                {
                    isLive = root.m_branches != null && root.m_branches.ContainsValue(reported.Owner);
                }
            }

            return reported with { IsCurrent = false, IsLive = isLive };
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
            else if (ReferenceEquals(e, this) && EventId is { } eventId)
            {
                GetRootCondition().RecordEventId(this, eventId.Value);
            }
        }

        /// <summary>
        /// Remembers the owner of an EventId, together with the number of times the owner
        /// was acknowledged and confirmed when the EventId was reported. Keeps the first record.
        /// </summary>
        private void RecordEventId(ConditionState owner, ByteString eventId)
        {
            (ByteString _, ReportedConditionEvent? reported) = owner.CaptureReportedEvent();
            RecordEventId(eventId, reported);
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
                ReleaseEventIdsOfEndedBranches();
                if (m_branchEventIds?.ContainsKey(eventId) != true)
                {
                    AddReportedEventId(eventId, reported);
                }
            }
        }

        /// <summary>
        /// Adds an EventId unless it is known and evicts the oldest ones, but none of an event that waits for its
        /// delivery: a client can only use it afterwards. The caller holds the EventIds lock.
        /// </summary>
        private void AddReportedEventId(ByteString eventId, ReportedConditionEvent reported)
        {
            m_reportedEventIds ??= [];
            if (!m_reportedEventIds.TryAdd(eventId, reported))
            {
                return;
            }

            (m_reportedEventIdOrder ??= new Queue<ByteString>()).Enqueue(eventId);
            for (int i = m_reportedEventIdOrder.Count;
                i > 0 && m_reportedEventIdOrder.Count > kMaxReportedEventIds;
                i--)
            {
                ByteString oldest = m_reportedEventIdOrder.Dequeue();
                if (m_eventQueue?.Contains(oldest) == true)
                {
                    m_reportedEventIdOrder.Enqueue(oldest);
                }
                else
                {
                    m_reportedEventIds.Remove(oldest);
                }
            }
        }

        /// <summary>
        /// Lets the EventIds of the branches that no longer exist be evicted like the others. The caller holds
        /// the EventIds lock.
        /// </summary>
        private void ReleaseEventIdsOfEndedBranches()
        {
            if (m_branchEventIds is not { Count: > 0 })
            {
                return;
            }

            List<ByteString>? ended = null;
            lock (m_branchesLock)
            {
                foreach (KeyValuePair<ByteString, ReportedConditionEvent> entry in m_branchEventIds)
                {
                    if (m_branches?.ContainsValue(entry.Value.Owner) != true)
                    {
                        (ended ??= []).Add(entry.Key);
                    }
                }
            }
            foreach (ByteString eventId in ended ?? [])
            {
                AddReportedEventId(eventId, m_branchEventIds[eventId]);
                m_branchEventIds.Remove(eventId);
            }
        }

        /// <summary>
        /// Removes a branch from the branch table, whatever EventId it is keyed by.
        /// </summary>
        private protected void RemoveBranch(ConditionState branch)
        {
            lock (m_branchesLock)
            {
                RemoveBranchEntry(branch);
            }
        }

        /// <summary>
        /// Keys a branch by its current EventId, whatever EventId it was keyed by before.
        /// </summary>
        private void RekeyBranch(ConditionState branch)
        {
            lock (m_branchesLock)
            {
                string newKey = branch.EventId!.Value.ToHexString(); // ConditionState.Initialize creates EventId
                RemoveBranchEntry(branch);
                (m_branches ??= [])[newKey] = branch;
            }
        }

        /// <summary>
        /// Re-keys a branch by its current EventId if it is in the branch table. A branch that ended since its
        /// event was delivered stays removed.
        /// </summary>
        private protected void RekeyBranchIfPresent(ConditionState branch)
        {
            lock (m_branchesLock)
            {
                if (RemoveBranchEntry(branch))
                {
                    string newKey = branch.EventId!.Value.ToHexString(); // ConditionState.Initialize creates EventId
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
        /// <param name="StateCount">The replaced states of the owner when the EventId was reported.</param>
        internal sealed record class ReportedConditionEvent(
            ConditionState Owner,
            bool IsCurrent,
            bool IsLive,
            uint AcknowledgeCount,
            uint ConfirmCount,
            bool WasAcknowledged = false,
            bool WasConfirmed = false,
            uint StateCount = 0)
        {
            /// <summary>
            /// True if another state that needs attention replaced the captured one.
            /// </summary>
            public bool IsReplaced => !IsCurrent && Owner.m_stateCount != StateCount;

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
        }

        /// <summary>
        /// Ends a transition when it is disposed.
        /// </summary>
        /// <param name="root">The condition, not a branch.</param>
        /// <param name="context">The context for the notifications.</param>
        internal readonly struct TransitionScope(ConditionState root, ISystemContext context) : IDisposable
        {
            /// <summary>
            /// Ends the transition. The outermost one then notifies the state observers and delivers the events.
            /// </summary>
            public void Dispose()
            {
                StateNotification notification = root.LeaveTransition(out bool deliver);
                try
                {
                    deliver |= notification.Notify(context);
                }
                finally
                {
                    if (deliver)
                    {
                        root.m_eventQueue!.Deliver();
                    }
                }
            }
        }

        /// <summary>
        /// A running call of a handler, a state observer or an event sink.
        /// </summary>
        /// <param name="condition">The condition that calls it.</param>
        /// <param name="outer">The callback that caused this one, or null.</param>
        internal sealed class CallbackScope(ConditionState condition, CallbackScope? outer) : IDisposable
        {
            /// <summary>The condition that calls it.</summary>
            public ConditionState Condition { get; } = condition;

            /// <summary>The callback that caused this one, or null.</summary>
            public CallbackScope? Outer { get; } = outer;

            /// <summary>Whether the callback returned.</summary>
            public bool IsEnded => Volatile.Read(ref m_ended);

            /// <summary>
            /// Ends the callback.
            /// </summary>
            public void Dispose()
            {
                Volatile.Write(ref m_ended, true);
                s_callback.Value = Outer;
            }

            private bool m_ended;
        }

        /// <summary>
        /// Leads from a callback to the calls it makes.
        /// </summary>
        private static readonly AsyncLocal<CallbackScope?> s_callback = new();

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
        /// The number of times this condition was confirmed.
        /// </summary>
        private protected uint m_confirmCount;

        /// <summary>
        /// The number of states that were replaced without becoming a branch.
        /// </summary>
        private uint m_stateCount;

        /// <summary>
        /// Guards the state of the condition and its branches, see <see cref="EnterTransition"/>. Nothing is
        /// reported or notified while it is held. Taken before the other locks.
        /// </summary>
        private readonly Lock m_transitionLock = new();
        private int m_transitionDepth;

        /// <summary>
        /// The deliveries of the state machines of the condition for the end of the transition; created with the
        /// first one. Protected by the transition lock.
        /// </summary>
        private Queue<Action>? m_deliveries;

        /// <summary>Whether a thread runs <see cref="m_deliveries"/>.</summary>
        private bool m_delivering;

        /// <summary>The methods that run a handler of the application, protected by the transition lock.</summary>
        private int m_handlers;

        /// <summary>
        /// Those of <see cref="m_handlers"/> that changed the condition: the change is not reported yet.
        /// </summary>
        private int m_changingHandlers;

        /// <summary>
        /// The condition whose method runs a handler of the application on this thread.
        /// </summary>
        [ThreadStatic]
        private static ConditionState? t_handled;

        /// <summary>
        /// Whether the handler on this thread changed <see cref="t_handled"/>.
        /// </summary>
        [ThreadStatic]
        private static bool t_handlerChanged;

        /// <summary>The condition and branches to notify after the transition in progress.</summary>
        private List<ConditionState>? m_changed;

        /// <summary>Whether events have to be delivered after the transition in progress.</summary>
        private bool m_deliverEvents;

        /// <summary>The events that wait for their delivery; created with the first one.</summary>
        private ConditionEventQueue? m_eventQueue;

        private const int kMaxReportedEventIds = 64;
        private readonly Lock m_reportedEventIdsLock = new();
        private Dictionary<ByteString, ReportedConditionEvent>? m_reportedEventIds;
        private Queue<ByteString>? m_reportedEventIdOrder;

        /// <summary>
        /// The EventIds that identified the trunk when it became a branch; not evicted while the branch exists.
        /// </summary>
        private Dictionary<ByteString, ReportedConditionEvent>? m_branchEventIds;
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
