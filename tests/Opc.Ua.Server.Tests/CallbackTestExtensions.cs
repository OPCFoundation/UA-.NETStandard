// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Invokes method bindings and value sources directly, the way tests called the
    /// removed delegate slots.
    /// </summary>
    internal static class CallbackTestExtensions
    {
        /// <summary>
        /// Calls the bound handler of <paramref name="method"/> with outputs sized to the
        /// declared output arguments, and copies the outputs to <paramref name="outputArguments"/>.
        /// Exceptions thrown by the handler propagate to the caller.
        /// </summary>
        /// <param name="method">The method.</param>
        /// <param name="context">The system context of the call.</param>
        /// <param name="objectId">The object the method is called on.</param>
        /// <param name="inputArguments">The input arguments.</param>
        /// <param name="outputArguments">Receives the output arguments, or <c>null</c>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="InvalidOperationException">The method has no binding.</exception>
        public static async ValueTask<ServiceResult> InvokeOnCallAsync(
            this MethodState method,
            ISystemContext context,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            IList<Variant>? outputArguments = null,
            CancellationToken cancellationToken = default)
        {
            MethodCallHandler handler = method.OnCall ??
                throw new InvalidOperationException("The method has no OnCall binding.");
            int outputCount = method.OutputArguments?.Value.Count ?? 0;
            var outputs = new Variant[outputCount];
            var call = new MethodCall(method, objectId, inputArguments, outputs);
            ServiceResult result = await handler(new NodeCallbackContext(context, cancellationToken), call)
                .ConfigureAwait(false);
            if (outputArguments != null)
            {
                outputArguments.Clear();
                foreach (Variant output in outputs)
                {
                    outputArguments.Add(output);
                }
            }
            return result;
        }

        /// <summary>
        /// Calls the read delegate of the <see cref="CallbackValueSource"/> of
        /// <paramref name="variable"/> directly, seeded with the stored value, without the
        /// access checks, index range or encoding handling of the variable.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <param name="context">The system context of the read.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result of the delegate (good when it reported none) and the value.</returns>
        /// <exception cref="InvalidOperationException">The variable has no callback read source.</exception>
        public static async ValueTask<(ServiceResult Result, Variant Value)> InvokeValueReadAsync(
            this BaseVariableState variable,
            ISystemContext context,
            CancellationToken cancellationToken = default)
        {
            if (variable.ValueSource is not CallbackValueSource { Read: { } read })
            {
                throw new InvalidOperationException("The variable has no callback read source.");
            }
            ValueReadResult result = await read(
                new NodeCallbackContext(context, cancellationToken),
                variable,
                new ValueReadRequest(
                    NumericRange.Null,
                    QualifiedName.Null,
                    variable.WrappedValue,
                    variable.StatusCode,
                    variable.Timestamp)).ConfigureAwait(false);
            return (result.Result ?? ServiceResult.Good, result.Value);
        }

        /// <summary>
        /// Calls the write delegate of the <see cref="CallbackValueSource"/> of
        /// <paramref name="variable"/> directly, without the access, type or index range
        /// checks of the variable.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <param name="context">The system context of the write.</param>
        /// <param name="value">The written value.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result of the delegate.</returns>
        /// <exception cref="InvalidOperationException">The variable has no callback write source.</exception>
        public static async ValueTask<ServiceResult> InvokeValueWriteAsync(
            this BaseVariableState variable,
            ISystemContext context,
            Variant value,
            CancellationToken cancellationToken = default)
        {
            if (variable.ValueSource is not CallbackValueSource { Write: { } write })
            {
                throw new InvalidOperationException("The variable has no callback write source.");
            }
            AttributeWriteResult result = await write(
                new NodeCallbackContext(context, cancellationToken),
                variable,
                new ValueWriteRequest(value, NumericRange.Null, StatusCodes.Good, DateTimeUtc.Now)).ConfigureAwait(false);
            return result.Result ?? ServiceResult.Good;
        }
    }
}
