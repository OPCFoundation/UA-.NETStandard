// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua
{
    /// <summary>
    /// Processes a method call without the object it is called on; the
    /// handler adds the output arguments.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="method">The method.</param>
    /// <param name="inputArguments">The input arguments.</param>
    /// <param name="outputArguments">The output arguments, pre-filled with
    /// the declared defaults.</param>
    [Obsolete(MigrationShim.Removed +
        "Use MethodCallHandler and MethodState.OnCall." +
        MigrationShim.NodeStateGuide)]
    public delegate ServiceResult GenericMethodCalledEventHandler(
        ISystemContext context,
        MethodState method,
        ArrayOf<Variant> inputArguments,
        List<Variant> outputArguments);

    /// <summary>
    /// Migration shims for the call slots of <see cref="MethodState"/> that
    /// 2.1 replaced with <see cref="MethodState.OnCall"/>, and for its
    /// synchronous <c>Call</c>.
    /// </summary>
    /// <remarks>
    /// Each slot is a property that keeps the 2.0.3 field name and delegate
    /// shape; except for <see cref="GenericMethodCalledEventHandler"/>, the
    /// delegate types are the ones 2.1 keeps in
    /// <see cref="Opc.Ua.Server.Fluent"/>. Assigning a slot installs one
    /// <see cref="MethodCallHandler"/> chosen the way 2.0.3 chose the slot it
    /// ran: <c>OnCallMethodWithResultAsync</c>, then <c>OnCallMethod2Async</c>,
    /// then <c>OnCallMethod2</c>, then <c>OnCallMethod</c>. Clearing every
    /// slot clears <see cref="MethodState.OnCall"/>. Assigning
    /// <see cref="MethodState.OnCall"/> directly discards the slots.
    /// </remarks>
    public static class MethodStateShims
    {
        private const string kCallSlot = MigrationShim.Removed +
            "A method has one call binding in 2.1. Assign MethodState.OnCall, for example " +
            "OnCall = MethodCall.FromSync((context, call) => ...)." +
            MigrationShim.NodeStateGuide;

        extension(MethodState method)
        {
            /// <summary>
            /// Processes a call; the handler adds the output arguments.
            /// </summary>
            [Obsolete(kCallSlot)]
            public GenericMethodCalledEventHandler? OnCallMethod
            {
                get => Current(method)?.Call;
                set => Update(method, slots => slots.Call = value);
            }

            /// <summary>
            /// Processes a call on an object; the handler adds the output
            /// arguments.
            /// </summary>
            [Obsolete(kCallSlot)]
            public GenericMethodCalledEventHandler2? OnCallMethod2
            {
                get => Current(method)?.Call2;
                set => Update(method, slots => slots.Call2 = value);
            }

            /// <summary>
            /// Processes a call on an object asynchronously; the handler adds
            /// the output arguments.
            /// </summary>
            [Obsolete(kCallSlot)]
            public GenericMethodCalledEventHandler2Async? OnCallMethod2Async
            {
                get => Current(method)?.Call2Async;
                set => Update(method, slots => slots.Call2Async = value);
            }

            /// <summary>
            /// Processes a call asynchronously and returns the output and
            /// input argument results.
            /// </summary>
            [Obsolete(kCallSlot)]
            public MethodCalledWithResultEventHandlerAsync? OnCallMethodWithResultAsync
            {
                get => Current(method)?.WithResultAsync;
                set => Update(method, slots => slots.WithResultAsync = value);
            }

            /// <summary>
            /// Calls the method synchronously, blocking on
            /// <see cref="MethodState.CallAsync(ISystemContext, NodeId, ArrayOf{Variant}, IList{ServiceResult}, IList{Variant}, System.Threading.CancellationToken)"/>.
            /// </summary>
            /// <param name="context">The system context.</param>
            /// <param name="objectId">The object the method is called on.</param>
            /// <param name="inputArguments">The input arguments.</param>
            /// <param name="argumentErrors">Receives the input argument results.</param>
            /// <param name="outputArguments">Receives the output arguments.</param>
            [Obsolete(MigrationShim.Removed +
                "Use await MethodState.CallAsync(...)." +
                MigrationShim.NodeStateGuide)]
            public ServiceResult Call(
                ISystemContext context,
                NodeId objectId,
                ArrayOf<Variant> inputArguments,
                IList<ServiceResult> argumentErrors,
                IList<Variant> outputArguments)
            {
                if (method == null)
                {
                    throw new ArgumentNullException(nameof(method));
                }
                return MigrationShim.Wait(method.CallAsync(
                    context, objectId, inputArguments, argumentErrors, outputArguments));
            }
        }

        private static Slots? Current(MethodState method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }
            if (!s_slots.TryGetValue(method, out Slots? slots))
            {
                return null;
            }
            lock (slots)
            {
                return slots.Installed != null && slots.Installed == method.OnCall ? slots : null;
            }
        }

        private static void Update(MethodState method, Action<Slots> assign)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }
            Slots slots = s_slots.GetValue(method, _ => new Slots());
            lock (slots)
            {
                if (slots.Installed == null || slots.Installed != method.OnCall)
                {
                    // OnCall was replaced through the 2.1 API: start over.
                    slots.Clear();
                }
                assign(slots);
                MethodCallHandler? handler = slots.Handler();
                slots.Installed = handler;
                method.OnCall = handler;
            }
        }

        private static readonly ConditionalWeakTable<MethodState, Slots> s_slots = new();

        /// <summary>
        /// The 2.0.3 slots of one method and the handler built from them.
        /// </summary>
        private sealed class Slots
        {
            public GenericMethodCalledEventHandler? Call;
            public GenericMethodCalledEventHandler2? Call2;
            public GenericMethodCalledEventHandler2Async? Call2Async;
            public MethodCalledWithResultEventHandlerAsync? WithResultAsync;
            public MethodCallHandler? Installed;

            public void Clear()
            {
                Call = null;
                Call2 = null;
                Call2Async = null;
                WithResultAsync = null;
                Installed = null;
            }

            public MethodCallHandler? Handler()
            {
                if (WithResultAsync is { } withResult)
                {
                    return async (context, call) => call.Complete(await withResult(
                        context.SystemContext,
                        call.Method,
                        call.ObjectId,
                        call.InputArguments,
                        context.CancellationToken).ConfigureAwait(false));
                }
                if (Call2Async is { } call2Async)
                {
                    return async (context, call) =>
                    {
                        var outputs = new List<Variant>(call.OutputArguments);
                        ServiceResult result = await call2Async(
                            context.SystemContext,
                            call.Method,
                            call.ObjectId,
                            call.InputArguments,
                            outputs,
                            context.CancellationToken).ConfigureAwait(false);
                        return SetOutputs(call, result, outputs);
                    };
                }
                if (Call2 is { } call2)
                {
                    return (context, call) =>
                    {
                        var outputs = new List<Variant>(call.OutputArguments);
                        ServiceResult result = call2(
                            context.SystemContext, call.Method, call.ObjectId, call.InputArguments, outputs);
                        return new ValueTask<ServiceResult>(SetOutputs(call, result, outputs));
                    };
                }
                if (Call is { } call1)
                {
                    return (context, call) =>
                    {
                        var outputs = new List<Variant>(call.OutputArguments);
                        ServiceResult result = call1(
                            context.SystemContext, call.Method, call.InputArguments, outputs);
                        return new ValueTask<ServiceResult>(SetOutputs(call, result, outputs));
                    };
                }
                return null;
            }

            /// <summary>
            /// Copies the outputs a 2.0.3 handler set by index into the call,
            /// as the 2.1 fluent builder does.
            /// </summary>
            private static ServiceResult SetOutputs(MethodCall call, ServiceResult result, List<Variant> outputs)
            {
                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
                Variant[] declared = call.OutputArguments;
                if (call.Method.OutputArguments == null && outputs.Count > 0)
                {
                    call.SetUndeclaredOutputArguments(outputs.ToArray());
                    return result;
                }
                for (int ii = 0; ii < declared.Length && ii < outputs.Count; ii++)
                {
                    declared[ii] = outputs[ii];
                }
                return result;
            }
        }
    }
}
