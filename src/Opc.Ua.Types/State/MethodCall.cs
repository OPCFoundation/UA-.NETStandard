// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// One call of a method, as its binding (<see cref="MethodState.OnCall"/>) sees it.
    /// </summary>
    /// <remarks>
    /// The input arguments passed the Executable, UserExecutable, count and data type
    /// checks; omitted optional trailing inputs are null values, so there is one entry
    /// per declared input argument. <see cref="OutputArguments"/> holds one entry per
    /// declared output argument, set to the default value of its data type; the binding
    /// replaces them. Outputs are returned for a good or uncertain result.
    /// </remarks>
    public sealed class MethodCall
    {
        /// <summary>
        /// Creates a call.
        /// </summary>
        /// <param name="method">The method.</param>
        /// <param name="objectId">The object the method is called on.</param>
        /// <param name="inputArguments">The checked input arguments.</param>
        /// <param name="outputArguments">The output arguments, set to their defaults.</param>
        public MethodCall(
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            Variant[] outputArguments)
        {
            Method = method ?? throw new ArgumentNullException(nameof(method));
            ObjectId = objectId;
            InputArguments = inputArguments;
            OutputArguments = outputArguments ?? [];
        }

        /// <summary>
        /// The method.
        /// </summary>
        public MethodState Method { get; }

        /// <summary>
        /// The object the method is called on.
        /// </summary>
        public NodeId ObjectId { get; }

        /// <summary>
        /// The checked input arguments, one per declared input argument.
        /// </summary>
        public ArrayOf<Variant> InputArguments { get; }

        /// <summary>
        /// The output arguments, one per declared output argument.
        /// </summary>
        public Variant[] OutputArguments { get; private set; }

        /// <summary>
        /// Sets the output arguments of a method that declares no <c>OutputArguments</c>
        /// property, so its outputs are not checked against a declaration.
        /// </summary>
        /// <param name="outputArguments">The output arguments.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="outputArguments"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// The method declares its output arguments; set <see cref="OutputArguments"/> instead.
        /// </exception>
        public void SetUndeclaredOutputArguments(Variant[] outputArguments)
        {
            if (outputArguments == null)
            {
                throw new ArgumentNullException(nameof(outputArguments));
            }
            if (Method.OutputArguments != null)
            {
                throw new InvalidOperationException(
                    "The method declares its output arguments; set OutputArguments instead.");
            }
            OutputArguments = outputArguments;
        }

        /// <summary>
        /// The results for the input arguments, or <c>null</c> when none were set.
        /// </summary>
        public ServiceResult[]? InputArgumentResults { get; private set; }

        /// <summary>
        /// Reports a result for one input argument (OPC 10000-4 5.12.2.2). Unset inputs
        /// report good.
        /// </summary>
        /// <param name="index">The position of the input argument.</param>
        /// <param name="result">The result.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="index"/> is not the position of an input argument.
        /// </exception>
        public void SetInputArgumentResult(int index, ServiceResult result)
        {
            if (index < 0 || index >= InputArguments.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            if (InputArgumentResults == null)
            {
                var results = new ServiceResult[InputArguments.Count];
                for (int ii = 0; ii < results.Length; ii++)
                {
                    results[ii] = ServiceResult.Good;
                }
                InputArgumentResults = results;
            }
            InputArgumentResults[index] = result ?? ServiceResult.Good;
        }

        /// <summary>
        /// Applies a complete invocation result: its outputs and input results.
        /// </summary>
        /// <param name="result">The result.</param>
        /// <returns>The operation result.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="result"/> is <c>null</c>.</exception>
        public ServiceResult Complete(MethodInvocationResult result)
        {
            if (result == null)
            {
                return ServiceResult.Create(
                    StatusCodes.BadUnexpectedError, "The Method returned no invocation result.");
            }
            if (result.InputArgumentResults.Count != 0 &&
                result.InputArgumentResults.Count != InputArguments.Count)
            {
                return ServiceResult.Create(
                    StatusCodes.BadUnexpectedError, "The Method returned an incomplete input-result array.");
            }
            if (ServiceResult.IsGoodOrUncertain(result.OperationResult) &&
                result.OutputArguments.Count != OutputArguments.Length)
            {
                return ServiceResult.Create(
                    StatusCodes.BadUnexpectedError, "The Method returned an incomplete output array.");
            }
            for (int ii = 0; ii < result.InputArgumentResults.Count; ii++)
            {
                SetInputArgumentResult(ii, result.InputArgumentResults[ii]);
            }
            if (ServiceResult.IsGoodOrUncertain(result.OperationResult))
            {
                for (int ii = 0; ii < OutputArguments.Length; ii++)
                {
                    OutputArguments[ii] = result.OutputArguments[ii];
                }
            }
            return result.OperationResult;
        }

        /// <summary>
        /// Binds a handler that completes synchronously.
        /// </summary>
        /// <param name="handler">The handler.</param>
        /// <returns>The binding for <see cref="MethodState.OnCall"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <c>null</c>.</exception>
        public static MethodCallHandler FromSync(Func<NodeCallbackContext, MethodCall, ServiceResult> handler)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            return (context, call) => new ValueTask<ServiceResult>(handler(context, call));
        }
    }

    /// <summary>
    /// The binding of a method (<see cref="MethodState.OnCall"/>).
    /// </summary>
    /// <param name="context">The context of the call.</param>
    /// <param name="call">The call; set its outputs.</param>
    /// <returns>The result of the call.</returns>
    public delegate ValueTask<ServiceResult> MethodCallHandler(NodeCallbackContext context, MethodCall call);
}
