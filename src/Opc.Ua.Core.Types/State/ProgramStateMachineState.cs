// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    public partial class ProgramStateMachineState
    {
        /// <summary>
        /// Claims execution ownership before an asynchronous runtime initializes this invocation.
        /// </summary>
        internal bool TryClaimExecution()
        {
            return Interlocked.CompareExchange(ref m_executionClaimed, 1, 0) == 0;
        }

        /// <summary>
        /// Releases execution ownership after the owner's resources have been drained.
        /// </summary>
        internal void ReleaseExecution()
        {
            Interlocked.Exchange(ref m_executionClaimed, 0);
        }

        /// <inheritdoc/>
        public override NodeId GetStateNodeId(uint stateId)
        {
            return ContainsElement(s_stateTable, stateId)
                ? new NodeId(stateId)
                : base.GetStateNodeId(stateId);
        }

        /// <inheritdoc/>
        public override uint GetStateId(NodeId stateNodeId)
        {
            return stateNodeId.NamespaceIndex == 0 &&
                stateNodeId.TryGetValue(out uint id) &&
                ContainsElement(s_stateTable, id)
                    ? id
                    : base.GetStateId(stateNodeId);
        }

        /// <inheritdoc/>
        public override NodeId GetTransitionNodeId(uint transitionId)
        {
            return ContainsElement(s_transitionTable, transitionId)
                ? new NodeId(transitionId)
                : base.GetTransitionNodeId(transitionId);
        }

        /// <inheritdoc/>
        public override uint GetTransitionId(NodeId transitionNodeId)
        {
            return transitionNodeId.NamespaceIndex == 0 &&
                transitionNodeId.TryGetValue(out uint id) &&
                ContainsElement(s_transitionTable, id)
                    ? id
                    : base.GetTransitionId(transitionNodeId);
        }

        private static bool ContainsElement(ElementInfo[] elements, uint id)
        {
            foreach (ElementInfo element in elements)
            {
                if (element.Id == id)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Initializes the object as a collection of counters which change value on read.
        /// </summary>
        protected override void OnAfterCreate(ISystemContext context, NodeState node, CancellationToken ct = default)
        {
            base.OnAfterCreate(context, node, ct);

            UpdateStateVariable(context, Objects.ProgramStateMachineType_Ready, CurrentState);
            UpdateTransitionVariable(context, 0, LastTransition);

            WireCauseMethods(context);
        }

        /// <summary>
        /// Binds each materialized cause method to the matching
        /// <c>OnXxx</c> handler and answers its <c>Executable</c> /
        /// <c>UserExecutable</c> attributes from
        /// <see cref="FiniteStateMachineState.IsCausePermitted"/>.
        /// </summary>
        /// <remarks>
        /// Part 3 §5.7 defines those attributes as "may this Method be
        /// called right now", which for a Part 16 cause is exactly what
        /// <c>IsCausePermitted</c> answers, and Part 4 §5.11.2 has
        /// <c>Call</c> refuse a non-executable Method with
        /// <c>Bad_NotExecutable</c>. Left unwired, the methods keep the
        /// <c>true</c> they were constructed with and a client can only
        /// discover which causes apply by calling one and being
        /// refused.
        /// <para>
        /// The five methods are optional placeholders on
        /// <c>ProgramStateMachineType</c>, so only the ones an instance
        /// actually declares are wired. They are matched on the browse
        /// name alone, without the namespace index: Part 10 names the
        /// causes, but a subtype that redeclares them (as the Boiler
        /// model does) puts them in its own namespace.
        /// Subclasses that override <see cref="OnAfterCreate"/> and
        /// call the base first can still replace any of these
        /// assignments.
        /// </para>
        /// <para>
        /// Called automatically from <see cref="OnAfterCreate"/>, which
        /// covers every instance whose type model declares the methods.
        /// Call it again after adding one of them to an already-created
        /// instance — <c>Create</c> rebuilds the child list from the
        /// type template, so children added by hand before it are not
        /// there when it runs.
        /// </para>
        /// </remarks>
        /// <param name="context">The system context.</param>
        public void WireCauseMethods(ISystemContext context)
        {
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            foreach (BaseInstanceState child in children)
            {
                if (child is not MethodState method)
                {
                    continue;
                }

                switch (method.BrowseName.Name)
                {
                    case BrowseNames.Start:
                        Wire(method, OnStart, IsStartExecutable, IsStartUserExecutable);
                        break;
                    case BrowseNames.Suspend:
                        Wire(method, OnSuspend, IsSuspendExecutable, IsSuspendUserExecutable);
                        break;
                    case BrowseNames.Resume:
                        Wire(method, OnResume, IsResumeExecutable, IsResumeUserExecutable);
                        break;
                    case BrowseNames.Halt:
                        Wire(method, OnHalt, IsHaltExecutable, IsHaltUserExecutable);
                        break;
                    case BrowseNames.Reset:
                        Wire(method, OnReset, IsResetExecutable, IsResetUserExecutable);
                        break;
                }
            }

            void Wire(
                MethodState method,
                Func<ISystemContext, MethodState, ArrayOf<Variant>, List<Variant>, ServiceResult> onCall,
                NodeAttributeEventHandler<bool> onReadExecutable,
                NodeAttributeEventHandler<bool> onReadUserExecutable)
            {
                method.OnCall = new CauseBinding(this, onCall).InvokeAsync;
                method.OnReadExecutable = onReadExecutable;
                method.OnReadUserExecutable = onReadUserExecutable;
            }
        }

        /// <summary>
        /// Whether <paramref name="handler"/> is a cause binding of this state machine,
        /// as <see cref="WireCauseMethods"/> assigns it.
        /// </summary>
        internal bool IsCauseBinding(MethodCallHandler handler)
        {
            return handler.Target is CauseBinding binding && ReferenceEquals(binding.Owner, this);
        }

        /// <summary>
        /// Whether <paramref name="handler"/> is the built-in cause handler of any program
        /// state machine. An application binding may replace it.
        /// </summary>
        internal static bool IsDefaultCauseBinding(MethodCallHandler? handler)
        {
            return handler?.Target is CauseBinding;
        }

        /// <summary>
        /// Binds a cause method to its handler, which fills a list of outputs.
        /// </summary>
        private sealed class CauseBinding
        {
            public CauseBinding(
                ProgramStateMachineState owner,
                Func<ISystemContext, MethodState, ArrayOf<Variant>, List<Variant>, ServiceResult> onCall)
            {
                Owner = owner;
                m_onCall = onCall;
            }

            public ProgramStateMachineState Owner { get; }

            public ValueTask<ServiceResult> InvokeAsync(NodeCallbackContext context, MethodCall call)
            {
                var outputs = new List<Variant>(call.OutputArguments);
                ServiceResult result = m_onCall(
                    context.SystemContext,
                    call.Method,
                    call.InputArguments,
                    outputs);
                for (int ii = 0; ii < outputs.Count && ii < call.OutputArguments.Length; ii++)
                {
                    call.OutputArguments[ii] = outputs[ii];
                }
                return new ValueTask<ServiceResult>(result);
            }

            private readonly Func<ISystemContext, MethodState, ArrayOf<Variant>, List<Variant>, ServiceResult> m_onCall;
        }

        /// <summary>
        /// The table of states belonging to the state machine.
        /// </summary>
        protected override ElementInfo[] StateTable => s_stateTable;

        /// <summary>
        /// A table of valid states.
        /// </summary>
        private static readonly ElementInfo[] s_stateTable =
        [
            new(Objects.ProgramStateMachineType_Ready, BrowseNames.Ready, 12),
            new(Objects.ProgramStateMachineType_Running, BrowseNames.Running, 13),
            new(Objects.ProgramStateMachineType_Suspended, BrowseNames.Suspended, 14),
            new(Objects.ProgramStateMachineType_Halted, BrowseNames.Halted, 11)
        ];

        /// <summary>
        /// The table of transitions belonging to the state machine.
        /// </summary>
        protected override ElementInfo[] TransitionTable => s_transitionTable;

        /// <summary>
        /// A table of valid transitions.
        /// </summary>
        private static readonly ElementInfo[] s_transitionTable =
        [
            new(Objects.ProgramStateMachineType_HaltedToReady, BrowseNames.HaltedToReady, 1),
            new(Objects.ProgramStateMachineType_ReadyToRunning, BrowseNames.ReadyToRunning, 2),
            new(Objects.ProgramStateMachineType_RunningToHalted, BrowseNames.RunningToHalted, 3),
            new(Objects.ProgramStateMachineType_RunningToReady, BrowseNames.RunningToReady, 4),
            new(
                Objects.ProgramStateMachineType_RunningToSuspended,
                BrowseNames.RunningToSuspended,
                5),
            new(
                Objects.ProgramStateMachineType_SuspendedToRunning,
                BrowseNames.SuspendedToRunning,
                6),
            new(
                Objects.ProgramStateMachineType_SuspendedToHalted,
                BrowseNames.SuspendedToHalted,
                7),
            new(Objects.ProgramStateMachineType_SuspendedToReady, BrowseNames.SuspendedToReady, 8),
            new(Objects.ProgramStateMachineType_ReadyToHalted, BrowseNames.ReadyToHalted, 9)
        ];

        /// <summary>
        /// The mapping between transitions and their from and to states.
        /// </summary>
        protected override uint[,] TransitionMappings => s_transitionMappings;

        /// <summary>
        /// A table of the to and from states for the transitions.
        /// </summary>
        private static readonly uint[,] s_transitionMappings = new uint[,]
        {
            {
                Objects.ProgramStateMachineType_HaltedToReady,
                Objects.ProgramStateMachineType_Halted,
                Objects.ProgramStateMachineType_Ready,
                1
            },
            {
                Objects.ProgramStateMachineType_ReadyToRunning,
                Objects.ProgramStateMachineType_Ready,
                Objects.ProgramStateMachineType_Running,
                1
            },
            {
                Objects.ProgramStateMachineType_RunningToHalted,
                Objects.ProgramStateMachineType_Running,
                Objects.ProgramStateMachineType_Halted,
                1
            },
            {
                Objects.ProgramStateMachineType_RunningToReady,
                Objects.ProgramStateMachineType_Running,
                Objects.ProgramStateMachineType_Ready,
                1
            },
            {
                Objects.ProgramStateMachineType_RunningToSuspended,
                Objects.ProgramStateMachineType_Running,
                Objects.ProgramStateMachineType_Suspended,
                1
            },
            {
                Objects.ProgramStateMachineType_SuspendedToRunning,
                Objects.ProgramStateMachineType_Suspended,
                Objects.ProgramStateMachineType_Running,
                1
            },
            {
                Objects.ProgramStateMachineType_SuspendedToHalted,
                Objects.ProgramStateMachineType_Suspended,
                Objects.ProgramStateMachineType_Halted,
                1
            },
            {
                Objects.ProgramStateMachineType_SuspendedToReady,
                Objects.ProgramStateMachineType_Suspended,
                Objects.ProgramStateMachineType_Ready,
                1
            },
            {
                Objects.ProgramStateMachineType_ReadyToHalted,
                Objects.ProgramStateMachineType_Ready,
                Objects.ProgramStateMachineType_Halted,
                1
            }
        };

        /// <summary>
        /// The mapping between causes, the current state and a transition.
        /// </summary>
        protected override uint[,] CauseMappings { get; } = new uint[,]
        {
            {
                Methods.ProgramStateMachineType_Reset,
                Objects.ProgramStateMachineType_Halted,
                Objects.ProgramStateMachineType_HaltedToReady
            },
            {
                Methods.ProgramStateMachineType_Start,
                Objects.ProgramStateMachineType_Ready,
                Objects.ProgramStateMachineType_ReadyToRunning
            },
            {
                Methods.ProgramStateMachineType_Suspend,
                Objects.ProgramStateMachineType_Running,
                Objects.ProgramStateMachineType_RunningToSuspended
            },
            {
                Methods.ProgramStateMachineType_Halt,
                Objects.ProgramStateMachineType_Running,
                Objects.ProgramStateMachineType_RunningToHalted
            },
            {
                Methods.ProgramStateMachineType_Resume,
                Objects.ProgramStateMachineType_Suspended,
                Objects.ProgramStateMachineType_SuspendedToRunning
            },
            {
                Methods.ProgramStateMachineType_Reset,
                Objects.ProgramStateMachineType_Suspended,
                Objects.ProgramStateMachineType_SuspendedToReady
            },
            {
                Methods.ProgramStateMachineType_Halt,
                Objects.ProgramStateMachineType_Suspended,
                Objects.ProgramStateMachineType_SuspendedToHalted
            },
            {
                Methods.ProgramStateMachineType_Halt,
                Objects.ProgramStateMachineType_Ready,
                Objects.ProgramStateMachineType_ReadyToHalted
            }
        };

        /// <summary>
        /// Creates an instance of an audit event.
        /// </summary>
        protected override AuditUpdateStateEventState CreateAuditEvent(
            ISystemContext context,
            MethodState causeMethod,
            uint causeId)
        {
            return new ProgramTransitionAuditEventState(null);
        }

        /// <summary>
        /// Updates an audit event after the method is invoked.
        /// </summary>
        protected override void UpdateAuditEvent(
            ISystemContext context,
            MethodState causeMethod,
            ArrayOf<Variant> inputArguments,
            uint causeId,
            AuditUpdateStateEventState e,
            ServiceResult? result)
        {
            base.UpdateAuditEvent(context, causeMethod, inputArguments, causeId, e, result);

            // update program specific event fields.
            if (ServiceResult.IsGood(result) && e is ProgramTransitionAuditEventState e2)
            {
                e2.SetChildValue(context, BrowseNames.Transition, LastTransition, false);
            }
        }

        /// <summary>
        /// Creates an instance of an transition event.
        /// </summary>
        protected override TransitionEventState? CreateTransitionEvent(
            ISystemContext context,
            uint transitionId,
            uint causeId)
        {
            if (TransitionHasEffect(context, transitionId))
            {
                return new ProgramTransitionEventState(null);
            }

            return null;
        }

        /// <summary>
        /// Checks whether the start method is executable.
        /// </summary>
        protected ServiceResult IsStartExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Start, false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Checks whether the start method is executable by the current user.
        /// </summary>
        protected ServiceResult IsStartUserExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Start, true);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the start method.
        /// </summary>
        protected virtual ServiceResult OnStart(
            ISystemContext context,
            MethodState method,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            return DoCause(
                context,
                method,
                Methods.ProgramStateMachineType_Start,
                inputArguments,
                outputArguments);
        }

        /// <summary>
        /// Checks whether the suspend method is executable.
        /// </summary>
        protected ServiceResult IsSuspendExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Suspend, false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Checks whether the suspend method is executable by the current user.
        /// </summary>
        protected ServiceResult IsSuspendUserExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Suspend, true);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the suspend method.
        /// </summary>
        protected virtual ServiceResult OnSuspend(
            ISystemContext context,
            MethodState method,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            return DoCause(
                context,
                method,
                Methods.ProgramStateMachineType_Suspend,
                inputArguments,
                outputArguments);
        }

        /// <summary>
        /// Checks whether the resume method is executable.
        /// </summary>
        protected ServiceResult IsResumeExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Resume, false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Checks whether the resume method is executable by the current user.
        /// </summary>
        protected ServiceResult IsResumeUserExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Resume, true);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the resume method.
        /// </summary>
        protected virtual ServiceResult OnResume(
            ISystemContext context,
            MethodState method,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            return DoCause(
                context,
                method,
                Methods.ProgramStateMachineType_Resume,
                inputArguments,
                outputArguments);
        }

        /// <summary>
        /// Checks whether the halt method is executable.
        /// </summary>
        protected ServiceResult IsHaltExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Halt, false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Checks whether the halt method is executable by the current user.
        /// </summary>
        protected ServiceResult IsHaltUserExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Halt, true);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the halt method.
        /// </summary>
        protected virtual ServiceResult OnHalt(
            ISystemContext context,
            MethodState method,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            return DoCause(
                context,
                method,
                Methods.ProgramStateMachineType_Halt,
                inputArguments,
                outputArguments);
        }

        /// <summary>
        /// Checks whether the reset method is executable.
        /// </summary>
        protected ServiceResult IsResetExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Reset, false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Checks whether the reset method is executable by the current user.
        /// </summary>
        protected ServiceResult IsResetUserExecutable(
            ISystemContext context,
            NodeState node,
            ref bool value)
        {
            value = IsCausePermitted(context, Methods.ProgramStateMachineType_Reset, true);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles the reset method.
        /// </summary>
        protected virtual ServiceResult OnReset(
            ISystemContext context,
            MethodState method,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            return DoCause(
                context,
                method,
                Methods.ProgramStateMachineType_Reset,
                inputArguments,
                outputArguments);
        }

        private int m_executionClaimed;
    }
}
