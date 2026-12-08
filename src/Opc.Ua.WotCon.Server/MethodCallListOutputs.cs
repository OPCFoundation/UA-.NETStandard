// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Opc.Ua.WotCon.Server
{
    /// <summary>
    /// Runs method handlers that write their outputs to a list against a
    /// <see cref="MethodCall"/>.
    /// </summary>
    internal static class MethodCallListOutputs
    {
        /// <summary>
        /// Calls <paramref name="handler"/> with a list pre-filled with the declared
        /// output defaults, then copies the list onto the output slots of the call.
        /// </summary>
        /// <param name="call">The call.</param>
        /// <param name="handler">The handler that fills the output list.</param>
        /// <returns>The result of the handler.</returns>
        public static async ValueTask<ServiceResult> CallAsync(
            MethodCall call,
            Func<List<Variant>, ValueTask<ServiceResult>> handler)
        {
            var outputs = new List<Variant>(call.OutputArguments);
            ServiceResult result = await handler(outputs).ConfigureAwait(false);
            for (int ii = 0; ii < outputs.Count && ii < call.OutputArguments.Length; ii++)
            {
                call.OutputArguments[ii] = outputs[ii];
            }
            return result;
        }
    }
}
