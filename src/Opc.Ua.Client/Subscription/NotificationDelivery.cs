// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Optional session capability for ordered notification delivery. The public engine
    /// contract and engines without a delivery policy continue to use ordinary dispatch.
    /// </summary>
    internal interface INotificationDelivery
    {
        /// <summary>
        /// Whether application values must be converted before the first callback.
        /// </summary>
        bool RequiresMaterializedNotifications { get; }

        /// <summary>
        /// Converts the entire message without modifying the received values.
        /// </summary>
        ValueTask<NotificationMessage> MaterializeNotificationAsync(
            NotificationMessage message, CancellationToken ct);

        /// <summary>
        /// Reports a received message that could not be delivered as typed values.
        /// </summary>
        void ReportDeliveryFailure(
            uint subscriptionId, NotificationMessage message, ServiceResult error,
            AcknowledgementHandle acknowledgement);

        /// <summary>
        /// Raises the classic session callback in the subscription's dispatch order.
        /// </summary>
        void OnMaterializedNotification(Subscription subscription, NotificationMessage message);
    }

    /// <summary>
    /// Prepares one complete delivery outside the protocol and dispatch locks.
    /// </summary>
    internal static class NotificationDelivery
    {
        /// <summary>
        /// Takes ownership of deferred bodies before conversion. On failure the original
        /// envelope, not a partially converted message or a rental, can escape to the caller.
        /// </summary>
        internal static async ValueTask<(NotificationMessage Message, ServiceResult? Error)> PrepareAsync(
            INotificationDelivery delivery, NotificationMessage received, CancellationToken ct)
        {
            try
            {
                DetachDeferredBodies(received);
                NotificationMessage typed = await delivery.MaterializeNotificationAsync(received, ct)
                    .ConfigureAwait(false);
                for (int i = 0; i < typed.NotificationData.Count; i++)
                {
                    if (!typed.NotificationData[i].TryGetValue(out NotificationData? payload) ||
                        payload is not (DataChangeNotification or EventNotificationList or StatusChangeNotification))
                    {
                        throw new ServiceResultException(StatusCodes.BadDecodingError,
                            $"Unsupported notification payload at NotificationData[{i}].");
                    }
                }
                typed.MoreNotifications = received.MoreNotifications;
                typed.StringTable = received.StringTable;
                return (typed, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return (received, ex is ServiceResultException sre ? sre.Result : new ServiceResult(ex));
            }
        }

        private static void DetachDeferredBodies(NotificationMessage message)
        {
            ExtensionObject[]? owned = null;
            int failed = -1;
            for (int i = 0; i < message.NotificationData.Count; i++)
            {
                ExtensionObject body = message.NotificationData[i];
                if (body.DeferredBodyLength < 0)
                {
                    continue;
                }
                owned ??= [.. message.NotificationData];
                // Release without recycling the decoded arrays: the notification now owns
                // them. In particular, a classic cache read must not rewind to the wire body.
                if (body.TryGetValue(out IEncodeable? decoded))
                {
                    owned[i] = new ExtensionObject(body.TypeId, decoded);
                }
                else
                {
                    failed = i;
                    owned[i] = body.TryGetAsBinary(out ByteString bytes)
                        ? new ExtensionObject(body.TypeId, bytes)
                        : new ExtensionObject(body.TypeId);
                }
                body.ReleaseDeferredBody();
            }
            if (owned != null)
            {
                message.NotificationData = owned;
            }
            if (failed >= 0)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError,
                    $"NotificationData[{failed}] could not be decoded.");
            }
        }
    }
}
