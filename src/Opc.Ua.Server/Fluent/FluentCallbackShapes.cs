// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Reads or writes the Value of a variable: the handler receives the stored value
    /// and may replace it. The framework applies the index range, the data encoding
    /// and the copy policy.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="node">The variable.</param>
    /// <param name="value">The value read or written.</param>
    public delegate ServiceResult NodeValueSimpleEventHandler(
        ISystemContext context,
        NodeState node,
        ref Variant value);

    /// <summary>
    /// Reads or writes the Value of a variable with its status code and source
    /// timestamp. A read handler applies the index range and the data encoding; a
    /// write handler receives the written elements of an index range write.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="node">The variable.</param>
    /// <param name="indexRange">The index range.</param>
    /// <param name="dataEncoding">The data encoding of a read.</param>
    /// <param name="value">The value read or written.</param>
    /// <param name="statusCode">The status code read or written.</param>
    /// <param name="timestamp">The source timestamp read or written.</param>
    public delegate ServiceResult NodeValueEventHandler(
        ISystemContext context,
        NodeState node,
        NumericRange indexRange,
        QualifiedName dataEncoding,
        ref Variant value,
        ref StatusCode statusCode,
        ref DateTimeUtc timestamp);

    /// <summary>
    /// The result of a <see cref="NodeValueEventHandlerAsync"/> read.
    /// </summary>
    /// <param name="Result">The operation result; a bad result fails the read.</param>
    /// <param name="Value">The value, with the index range and data encoding applied.</param>
    /// <param name="StatusCode">The status code of the value.</param>
    /// <param name="SourceTimestamp">
    /// The source timestamp; <see cref="DateTimeUtc.MinValue"/> uses the current time.
    /// </param>
    public readonly record struct AttributeReadResult(
        ServiceResult Result,
        Variant Value,
        StatusCode StatusCode,
        DateTimeUtc SourceTimestamp);

    /// <summary>
    /// The result of a <see cref="NodeValueSimpleEventHandlerAsync"/> read. The
    /// framework applies the stored status code and timestamp, the index range, the
    /// data encoding and the copy policy.
    /// </summary>
    /// <param name="Result">The operation result; a bad result fails the read.</param>
    /// <param name="Value">The value.</param>
    public readonly record struct AttributeSimpleReadResult(
        ServiceResult Result,
        Variant Value);

    /// <summary>
    /// Reads the Value of a variable with its status code and source timestamp; the
    /// handler applies the index range and the data encoding.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="node">The variable.</param>
    /// <param name="indexRange">The index range.</param>
    /// <param name="dataEncoding">The data encoding.</param>
    /// <param name="cancellationToken">The cancellation token of the request.</param>
    public delegate ValueTask<AttributeReadResult> NodeValueEventHandlerAsync(
        ISystemContext context,
        NodeState node,
        NumericRange indexRange,
        QualifiedName dataEncoding,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads the Value of a variable.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="node">The variable.</param>
    /// <param name="cancellationToken">The cancellation token of the request.</param>
    public delegate ValueTask<AttributeSimpleReadResult> NodeValueSimpleEventHandlerAsync(
        ISystemContext context,
        NodeState node,
        CancellationToken cancellationToken);

    /// <summary>
    /// Writes the Value of a variable, including the elements of an index range write.
    /// On success the variable stores the value.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="node">The variable.</param>
    /// <param name="indexRange">The index range, or a null range for the whole value.</param>
    /// <param name="value">The written value.</param>
    /// <param name="cancellationToken">The cancellation token of the request.</param>
    public delegate ValueTask<AttributeWriteResult> NodeValueWriteEventHandlerAsync(
        ISystemContext context,
        NodeState node,
        NumericRange indexRange,
        Variant value,
        CancellationToken cancellationToken);

    /// <summary>
    /// Writes the Value of a variable. On success the variable stores the value; an
    /// index range write is rejected.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="node">The variable.</param>
    /// <param name="value">The written value.</param>
    /// <param name="cancellationToken">The cancellation token of the request.</param>
    public delegate ValueTask<AttributeWriteResult> NodeValueSimpleWriteEventHandlerAsync(
        ISystemContext context,
        NodeState node,
        Variant value,
        CancellationToken cancellationToken);

    /// <summary>
    /// Processes a method call; the handler adds the output arguments.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="method">The method.</param>
    /// <param name="objectId">The object the method is called on.</param>
    /// <param name="inputArguments">The input arguments.</param>
    /// <param name="outputArguments">The output arguments.</param>
    public delegate ServiceResult GenericMethodCalledEventHandler2(
        ISystemContext context,
        MethodState method,
        NodeId objectId,
        ArrayOf<Variant> inputArguments,
        List<Variant> outputArguments);

    /// <summary>
    /// Processes a method call asynchronously; the handler adds the output arguments.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="method">The method.</param>
    /// <param name="objectId">The object the method is called on.</param>
    /// <param name="inputArguments">The input arguments.</param>
    /// <param name="outputArguments">The output arguments.</param>
    /// <param name="cancellationToken">The cancellation token of the request.</param>
    public delegate ValueTask<ServiceResult> GenericMethodCalledEventHandler2Async(
        ISystemContext context,
        MethodState method,
        NodeId objectId,
        ArrayOf<Variant> inputArguments,
        List<Variant> outputArguments,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Processes a method call with operation and per-input diagnostic results.
    /// </summary>
    /// <param name="context">The system context.</param>
    /// <param name="method">The method.</param>
    /// <param name="objectId">The object the method is called on.</param>
    /// <param name="inputArguments">The input arguments.</param>
    /// <param name="cancellationToken">The cancellation token of the request.</param>
    public delegate ValueTask<MethodInvocationResult> MethodCalledWithResultEventHandlerAsync(
        ISystemContext context,
        MethodState method,
        NodeId objectId,
        ArrayOf<Variant> inputArguments,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Convenience shapes of the fluent <c>OnRead</c>, <c>OnWrite</c>, <c>OnCall</c>
    /// and <c>OnCallWithResult</c> callbacks.
    /// </summary>
    /// <remarks>
    /// Each overload adapts its handler to the master overload of the builder:
    /// <see cref="INodeBuilder.OnRead(ValueReadCallback)"/>,
    /// <see cref="INodeBuilder.OnWrite(ValueWriteCallback)"/> and
    /// <see cref="INodeBuilder.OnCall(MethodCallHandler)"/>, which take the value
    /// source and method call objects. The shapes differ in their parameter count,
    /// <c>ref</c> parameters or return type, so a lambda or method group binds to
    /// one overload without a cast.
    /// </remarks>
    public static class FluentCallbackExtensions
    {
        /// <summary>
        /// Reads the value of the variable through <paramref name="handler"/>, which
        /// receives the stored value and may replace it.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnRead(this INodeBuilder builder, NodeValueSimpleEventHandler handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Reads the value, status code and source timestamp of the variable through
        /// <paramref name="handler"/>, which applies the index range and data encoding.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnRead(this INodeBuilder builder, NodeValueEventHandler handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Reads the value of the variable through the asynchronous
        /// <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnRead(this INodeBuilder builder, NodeValueSimpleEventHandlerAsync handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Reads the value, status code and source timestamp of the variable through
        /// the asynchronous <paramref name="handler"/>, which applies the index range
        /// and data encoding.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnRead(this INodeBuilder builder, NodeValueEventHandlerAsync handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Passes written values to <paramref name="handler"/>, which may replace the
        /// value the variable stores.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnWrite(this INodeBuilder builder, NodeValueSimpleEventHandler handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Passes written values, including the elements of an index range write, with
        /// their status code and source timestamp to <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnWrite(this INodeBuilder builder, NodeValueEventHandler handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Passes written values to the asynchronous <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnWrite(this INodeBuilder builder, NodeValueSimpleWriteEventHandlerAsync handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Passes written values, including the elements of an index range write, to
        /// the asynchronous <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnWrite(this INodeBuilder builder, NodeValueWriteEventHandlerAsync handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Binds a method handler that completes synchronously and sets
        /// <see cref="MethodCall.OutputArguments"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnCall(
            this INodeBuilder builder,
            Func<NodeCallbackContext, MethodCall, ServiceResult> handler)
        {
            return Builder(builder).OnCall(MethodCall.FromSync(handler));
        }

        /// <summary>
        /// Binds a method handler that adds the output arguments.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnCall(this INodeBuilder builder, GenericMethodCalledEventHandler2 handler)
        {
            return Builder(builder).OnCall(FluentCallbackAdapters.Call(handler));
        }

        /// <summary>
        /// Binds an asynchronous method handler that adds the output arguments.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnCall(this INodeBuilder builder, GenericMethodCalledEventHandler2Async handler)
        {
            return Builder(builder).OnCall(FluentCallbackAdapters.Call(handler));
        }

        /// <summary>
        /// Binds a method handler that returns the operation result, the outputs and
        /// the per-input results.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder OnCallWithResult(
            this INodeBuilder builder,
            MethodCalledWithResultEventHandlerAsync handler)
        {
            return Builder(builder).OnCall(FluentCallbackAdapters.Call(handler));
        }

        /// <summary>
        /// Binds a method handler that returns the operation result, the outputs and
        /// the per-input results.
        /// </summary>
        /// <typeparam name="TState">The type of the method.</typeparam>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static INodeBuilder<TState> OnCallWithResult<TState>(
            this INodeBuilder<TState> builder,
            MethodCalledWithResultEventHandlerAsync handler)
            where TState : NodeState
        {
            Builder(builder).OnCall(FluentCallbackAdapters.Call(handler));
            return builder;
        }

        /// <summary>
        /// Reads the value of the materialized variables through
        /// <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnRead(this IVirtualNodeBuilder builder, NodeValueSimpleEventHandler handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Reads the value, status code and source timestamp of the materialized
        /// variables through <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnRead(this IVirtualNodeBuilder builder, NodeValueEventHandler handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Reads the value of the materialized variables through the asynchronous
        /// <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnRead(
            this IVirtualNodeBuilder builder,
            NodeValueSimpleEventHandlerAsync handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Reads the value, status code and source timestamp of the materialized
        /// variables through the asynchronous <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnRead(this IVirtualNodeBuilder builder, NodeValueEventHandlerAsync handler)
        {
            return Builder(builder).OnRead(FluentCallbackAdapters.Read(handler));
        }

        /// <summary>
        /// Passes values written to the materialized variables to
        /// <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnWrite(this IVirtualNodeBuilder builder, NodeValueSimpleEventHandler handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Passes values written to the materialized variables, with their status code
        /// and source timestamp, to <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnWrite(this IVirtualNodeBuilder builder, NodeValueEventHandler handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Passes values written to the materialized variables to the asynchronous
        /// <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnWrite(
            this IVirtualNodeBuilder builder,
            NodeValueSimpleWriteEventHandlerAsync handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Passes values written to the materialized variables, including the elements
        /// of an index range write, to the asynchronous <paramref name="handler"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnWrite(
            this IVirtualNodeBuilder builder,
            NodeValueWriteEventHandlerAsync handler)
        {
            return Builder(builder).OnWrite(FluentCallbackAdapters.Write(handler));
        }

        /// <summary>
        /// Binds a method handler of the materialized methods that completes
        /// synchronously and sets <see cref="MethodCall.OutputArguments"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnCall(
            this IVirtualNodeBuilder builder,
            Func<NodeCallbackContext, MethodCall, ServiceResult> handler)
        {
            return Builder(builder).OnCall(MethodCall.FromSync(handler));
        }

        /// <summary>
        /// Binds a method handler of the materialized methods that adds the output
        /// arguments.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnCall(
            this IVirtualNodeBuilder builder,
            GenericMethodCalledEventHandler2 handler)
        {
            return Builder(builder).OnCall(FluentCallbackAdapters.Call(handler));
        }

        /// <summary>
        /// Binds an asynchronous method handler of the materialized methods that adds
        /// the output arguments.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnCall(
            this IVirtualNodeBuilder builder,
            GenericMethodCalledEventHandler2Async handler)
        {
            return Builder(builder).OnCall(FluentCallbackAdapters.Call(handler));
        }

        /// <summary>
        /// Binds a method handler of the materialized methods that returns the
        /// operation result, the outputs and the per-input results.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="handler">The method handler.</param>
        /// <returns>The builder.</returns>
        public static IVirtualNodeBuilder OnCallWithResult(
            this IVirtualNodeBuilder builder,
            MethodCalledWithResultEventHandlerAsync handler)
        {
            return Builder(builder).OnCall(FluentCallbackAdapters.Call(handler));
        }

        private static T Builder<T>(T builder)
            where T : class
        {
            return builder ?? throw new ArgumentNullException(nameof(builder));
        }
    }

    /// <summary>
    /// Adapts the convenience callback shapes to value source and method call
    /// callbacks.
    /// </summary>
    internal static class FluentCallbackAdapters
    {
        /// <summary>
        /// Whether a write callback passes index range writes to its handler.
        /// </summary>
        public static bool AcceptsIndexRangeWrites(ValueWriteCallback? write)
        {
            return write?.Target is RangeWrite;
        }

        public static ValueReadCallback Read(NodeValueSimpleEventHandler handler)
        {
            Required(handler);
            return CallbackValueSource.FromHandlers(
                (NodeCallbackContext context, BaseVariableState node, ref Variant value) =>
                    handler(context.SystemContext, node, ref value)).Read!;
        }

        public static ValueWriteCallback Write(NodeValueSimpleEventHandler handler)
        {
            Required(handler);
            return CallbackValueSource.FromHandlers(
                null,
                (NodeCallbackContext context, BaseVariableState node, ref Variant value) =>
                    handler(context.SystemContext, node, ref value)).Write!;
        }

        public static ValueReadCallback Read(NodeValueEventHandler handler)
        {
            Required(handler);
            return (context, node, request) =>
            {
                Variant value = request.CachedValue;
                StatusCode statusCode = request.CachedStatusCode;
                DateTimeUtc timestamp = request.CachedTimestamp == DateTimeUtc.MinValue
                    ? DateTimeUtc.Now
                    : request.CachedTimestamp;
                ServiceResult result = handler(
                    context.SystemContext,
                    node,
                    request.IndexRange,
                    request.DataEncoding,
                    ref value,
                    ref statusCode,
                    ref timestamp);
                return new ValueTask<ValueReadResult>(ServiceResult.IsBad(result)
                    ? ValueReadResult.FromError(result)
                    : new ValueReadResult(value, statusCode, timestamp)
                    {
                        Result = result,
                        IndexRangeApplied = true
                    });
            };
        }

        public static ValueWriteCallback Write(NodeValueEventHandler handler)
        {
            Required(handler);
            return new RangeWrite((context, node, request) =>
            {
                Variant value = request.Value;
                StatusCode statusCode = request.StatusCode;
                DateTimeUtc timestamp = request.SourceTimestamp;
                ServiceResult result = handler(
                    context.SystemContext,
                    node,
                    request.IndexRange,
                    QualifiedName.Null,
                    ref value,
                    ref statusCode,
                    ref timestamp);
                if (ServiceResult.IsBad(result))
                {
                    return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(result));
                }
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(result)
                {
                    ValueToStore = value,
                    StatusCodeToStore = statusCode,
                    TimestampToStore = timestamp
                });
            }).InvokeAsync;
        }

        public static ValueReadCallback Read(NodeValueSimpleEventHandlerAsync handler)
        {
            Required(handler);
            return async (context, node, request) =>
            {
                AttributeSimpleReadResult result = await handler(
                    context.SystemContext, node, context.CancellationToken).ConfigureAwait(false);
                return ServiceResult.IsBad(result.Result)
                    ? ValueReadResult.FromError(result.Result)
                    : new ValueReadResult(result.Value) { Result = result.Result };
            };
        }

        public static ValueReadCallback Read(NodeValueEventHandlerAsync handler)
        {
            Required(handler);
            return async (context, node, request) =>
            {
                AttributeReadResult result = await handler(
                    context.SystemContext,
                    node,
                    request.IndexRange,
                    request.DataEncoding,
                    context.CancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result.Result))
                {
                    return ValueReadResult.FromError(result.Result);
                }
                DateTimeUtc timestamp = result.SourceTimestamp == DateTimeUtc.MinValue
                    ? DateTimeUtc.Now
                    : result.SourceTimestamp;
                return new ValueReadResult(result.Value, result.StatusCode, timestamp)
                {
                    Result = result.Result,
                    IndexRangeApplied = true
                };
            };
        }

        public static ValueWriteCallback Write(NodeValueSimpleWriteEventHandlerAsync handler)
        {
            Required(handler);
            return (context, node, request) =>
                handler(context.SystemContext, node, request.Value, context.CancellationToken);
        }

        public static ValueWriteCallback Write(NodeValueWriteEventHandlerAsync handler)
        {
            Required(handler);
            return new RangeWrite((context, node, request) =>
                handler(context.SystemContext, node, request.IndexRange, request.Value, context.CancellationToken))
                .InvokeAsync;
        }

        public static MethodCallHandler Call(GenericMethodCalledEventHandler2 handler)
        {
            Required(handler);
            return (context, call) =>
            {
                // Pre-filled with the declared defaults, as handlers set outputs by index.
                var outputs = new List<Variant>(call.OutputArguments);
                ServiceResult result = handler(
                    context.SystemContext, call.Method, call.ObjectId, call.InputArguments, outputs);
                return new ValueTask<ServiceResult>(SetOutputs(call, result, outputs));
            };
        }

        public static MethodCallHandler Call(GenericMethodCalledEventHandler2Async handler)
        {
            Required(handler);
            return async (context, call) =>
            {
                // Pre-filled with the declared defaults, as handlers set outputs by index.
                var outputs = new List<Variant>(call.OutputArguments);
                ServiceResult result = await handler(
                    context.SystemContext,
                    call.Method,
                    call.ObjectId,
                    call.InputArguments,
                    outputs,
                    context.CancellationToken).ConfigureAwait(false);
                return SetOutputs(call, result, outputs);
            };
        }

        public static MethodCallHandler Call(MethodCalledWithResultEventHandlerAsync handler)
        {
            Required(handler);
            return async (context, call) => call.Complete(await handler(
                context.SystemContext,
                call.Method,
                call.ObjectId,
                call.InputArguments,
                context.CancellationToken).ConfigureAwait(false));
        }

        /// <summary>
        /// Copies the outputs a handler added into the pre-sized outputs of the call.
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

        private static void Required(Delegate handler)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
        }

        /// <summary>
        /// A write callback that receives index range writes.
        /// </summary>
        private sealed class RangeWrite
        {
            public RangeWrite(ValueWriteCallback inner)
            {
                m_inner = inner;
            }

            public ValueTask<AttributeWriteResult> InvokeAsync(
                NodeCallbackContext context,
                BaseVariableState variable,
                ValueWriteRequest request)
            {
                return m_inner(context, variable, request);
            }

            private readonly ValueWriteCallback m_inner;
        }
    }
}
