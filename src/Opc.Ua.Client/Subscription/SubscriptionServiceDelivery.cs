// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Preserves completed subscription control operations when local header conversion fails.
    /// </summary>
    internal static class SubscriptionServiceDelivery
    {
        /// <summary>
        /// Uses the physical session's protocol path for calls that consume only standard control fields.
        /// </summary>
        internal static ISessionClient Control(ISession session)
        {
            return session is Session physical ? physical.ControlServices : session;
        }

        /// <summary>
        /// Separates a received result from its delivery error so the caller can apply the server's
        /// decision before reporting the failure. Transport errors and service faults still propagate.
        /// </summary>
        /// <typeparam name="T">The expected server response.</typeparam>
        /// <param name="send">Invokes the control operation once.</param>
        /// <returns>The server response and any local conversion error.</returns>
        internal static async ValueTask<(T Response, ComplexTypeDeliveryException? Error)> ReceiveAsync<T>(
            Func<ValueTask<T>> send) where T : class, IServiceResponse
        {
            try
            {
                return (await send().ConfigureAwait(false), null);
            }
            catch (ComplexTypeDeliveryException ex) when (ex.Response is T received)
            {
                return (received, ex);
            }
        }
    }
}
