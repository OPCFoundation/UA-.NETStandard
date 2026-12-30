// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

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
        /// <param name="projectFailure">Optionally excludes undeliverable fields from the applied result.</param>
        /// <returns>The server response and any local conversion error.</returns>
        internal static async ValueTask<(T Response, ComplexTypeDeliveryException? Error)> ReceiveAsync<T>(
            Func<ValueTask<T>> send, Func<T, T>? projectFailure = null) where T : class, IServiceResponse
        {
            try
            {
                return (await send().ConfigureAwait(false), null);
            }
            catch (ComplexTypeDeliveryException ex) when (ex.Response is T received)
            {
                return (projectFailure == null ? received : projectFailure(received), ex);
            }
        }
    }

    /// <summary>
    /// Shared diagnostics for subscription control operations.
    /// </summary>
    internal static partial class SubscriptionServiceDeliveryLog
    {
        /// <summary>
        /// Distinguishes a local delivery failure from a failed wire operation.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.SubscriptionServiceDelivery + 0, Level = LogLevel.Error,
            Message = "Subscription {SubscriptionId}: server responded but local delivery failed: {StatusCode}.")]
        public static partial void SubscriptionServiceDeliveryFailed(
            this ILogger logger,
            Exception exception,
            uint subscriptionId,
            StatusCode statusCode);

        /// <summary>
        /// Reports a secondary failure while completing an already accepted monitored-item creation.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.SubscriptionServiceDelivery + 1, Level = LogLevel.Error,
            Message = "Subscription {SubscriptionId}: publishing activation or its local delivery failed " +
                "after the server returned monitored-item IDs.")]
        public static partial void SubscriptionActivationFailedAfterItemCreation(
            this ILogger logger,
            Exception exception,
            uint subscriptionId);
    }
}
