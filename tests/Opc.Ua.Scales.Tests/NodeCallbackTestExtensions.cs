// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Scales.Tests
{
    /// <summary>
    /// Invokes the value source and method handler of a node directly, the way the
    /// tests invoked the removed per-node handler slots.
    /// </summary>
    internal static class NodeCallbackTestExtensions
    {
        /// <summary>
        /// Runs the write delegate of the variable's <see cref="CallbackValueSource"/>.
        /// </summary>
        public static ValueTask<AttributeWriteResult> WriteThroughSourceAsync(
            this BaseVariableState variable,
            ISystemContext context,
            Variant value,
            CancellationToken cancellationToken = default)
        {
            if (variable.ValueSource is not CallbackValueSource { Write: { } write })
            {
                throw new InvalidOperationException(
                    $"{variable.BrowseName} has no write callback.");
            }
            return write(
                new NodeCallbackContext(context, cancellationToken),
                variable,
                new ValueWriteRequest(value, NumericRange.Null, StatusCodes.Good, DateTimeUtc.Now));
        }

        /// <summary>
        /// Runs the read delegate of the variable's <see cref="CallbackValueSource"/>.
        /// </summary>
        public static ValueTask<ValueReadResult> ReadThroughSourceAsync(
            this BaseVariableState variable,
            ISystemContext context,
            CancellationToken cancellationToken = default)
        {
            if (variable.ValueSource is not CallbackValueSource { Read: { } read })
            {
                throw new InvalidOperationException(
                    $"{variable.BrowseName} has no read callback.");
            }
            return read(
                new NodeCallbackContext(context, cancellationToken),
                variable,
                new ValueReadRequest(
                    NumericRange.Null,
                    QualifiedName.Null,
                    variable.Value,
                    variable.StatusCode,
                    variable.Timestamp));
        }

        /// <summary>
        /// Runs <see cref="MethodState.OnCall"/> with the given inputs and copies the
        /// output arguments (pre-sized to the declared outputs) into <paramref name="outputs"/>.
        /// </summary>
        public static async ValueTask<ServiceResult> InvokeOnCallAsync(
            this MethodState method,
            ISystemContext context,
            NodeId objectId,
            ArrayOf<Variant> inputs,
            IList<Variant>? outputs = null,
            CancellationToken cancellationToken = default)
        {
            MethodCallHandler handler = method.OnCall ??
                throw new InvalidOperationException($"{method.BrowseName} has no OnCall handler.");
            int outputCount = method.OutputArguments?.Value.Count ?? 0;
            var call = new MethodCall(method, objectId, inputs, new Variant[outputCount]);
            ServiceResult result = await handler(
                new NodeCallbackContext(context, cancellationToken),
                call).ConfigureAwait(false);
            if (outputs != null)
            {
                outputs.Clear();
                foreach (Variant output in call.OutputArguments)
                {
                    outputs.Add(output);
                }
            }
            return result;
        }

        /// <summary>
        /// Copies one output of a typed method result into <paramref name="target"/>
        /// and returns the result of the call, the way the removed synchronous
        /// typed handlers returned it with a <c>ref</c> output.
        /// </summary>
        /// <typeparam name="TResult">The type returned by the callback.</typeparam>
        /// <typeparam name="TOutput">The output value type extracted from the callback result.</typeparam>
        public static ServiceResult Assign<TResult, TOutput>(
            TResult result,
            Func<TResult, (ServiceResult Result, TOutput Output)> select,
            ref TOutput target)
        {
            (ServiceResult serviceResult, TOutput output) = select(result);
            target = output;
            return serviceResult;
        }
    }
}
