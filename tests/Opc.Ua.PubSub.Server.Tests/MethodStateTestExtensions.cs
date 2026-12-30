// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Opc.Ua.PubSub.Server.Tests
{
    /// <summary>
    /// Invokes the <see cref="MethodState.OnCall"/> handler of a method directly,
    /// bypassing the argument checks of the Call service, the way the tests used
    /// to call the removed OnCallMethod slot.
    /// </summary>
    internal static class MethodStateTestExtensions
    {
        /// <summary>
        /// Runs the bound handler with output slots sized to the declared output
        /// arguments, as <c>MethodState.CallAsync</c>
        /// does, and copies the outputs the call returns to <paramref name="outputs"/>.
        /// </summary>
        /// <remarks>
        /// A method without an OutputArguments property returns the outputs its handler
        /// set through <see cref="MethodCall.SetUndeclaredOutputArguments"/>.
        /// </remarks>
        public static async ValueTask<ServiceResult> InvokeAsync(
            this MethodState method,
            ISystemContext context,
            ArrayOf<Variant> inputs,
            List<Variant>? outputs = null,
            NodeId objectId = default)
        {
            MethodCallHandler handler = method.OnCall ??
                throw new InvalidOperationException($"Method {method.BrowseName} has no handler.");
            int declared = method.OutputArguments?.Value.Count ?? 0;
            var call = new MethodCall(method, objectId, inputs, new Variant[declared]);
            ServiceResult result = await handler(new NodeCallbackContext(context), call).ConfigureAwait(false);
            if (outputs != null)
            {
                outputs.Clear();
                outputs.AddRange(call.OutputArguments);
            }
            return result;
        }
    }
}
