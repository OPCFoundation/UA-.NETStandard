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
        /// Gets whether the engine must convert application values before the first callback.
        /// </summary>
        /// <value><see langword="true"/> for materialized delivery; otherwise, <see langword="false"/>.</value>
        bool RequiresMaterializedNotifications { get; }

        /// <summary>
        /// A replacement decoder cannot be acquired until the session and its channel are ready.
        /// </summary>
        bool NotificationRecoveryInProgress { get; }

        /// <summary>
        /// Converts the entire message without modifying the received values.
        /// </summary>
        /// <param name="message">The received notification with its deferred bodies detached.</param>
        /// <param name="ct">Cancels discovery and conversion for this delivery.</param>
        /// <returns>A complete message ready for callbacks and item caches, never a partially converted one.</returns>
        /// <exception cref="ServiceResultException">An application value could not be materialized.</exception>
        ValueTask<NotificationMessage> MaterializeNotificationAsync(
            NotificationMessage message,
            CancellationToken ct);

        /// <summary>
        /// Reports a received message that could not be delivered as typed values.
        /// </summary>
        /// <param name="subscriptionId">The server identifier of the subscription that received the message.</param>
        /// <param name="message">The original message, with any recoverable encoded values preserved.</param>
        /// <param name="error">The local conversion failure, including the affected field paths when known.</param>
        /// <param name="acknowledgement">
        /// The handle for confirming this message, or the default handle if confirmation is unavailable.
        /// </param>
        void ReportDeliveryFailure(
            uint subscriptionId,
            NotificationMessage message,
            ServiceResult error,
            AcknowledgementHandle acknowledgement);

        /// <summary>
        /// Raises the classic session callback in the subscription's dispatch order.
        /// </summary>
        /// <param name="subscription">The classic subscription that owns the notification.</param>
        /// <param name="message">The successfully materialized notification and its string table.</param>
        void OnMaterializedNotification(Subscription subscription, NotificationMessage message);
    }

    /// <summary>
    /// Prepares one complete delivery outside the protocol and dispatch locks.
    /// </summary>
    internal static class NotificationDelivery
    {
        /// <summary>
        /// Separates the observer's message and mutable status changes from the engine's recovery inputs.
        /// The application values have already been detached and do not drive protocol processing.
        /// </summary>
        internal static NotificationMessage ForFailureObserver(NotificationMessage message)
        {
            return new NotificationMessage
            {
                SequenceNumber = message.SequenceNumber,
                PublishTime = message.PublishTime,
                MoreNotifications = message.MoreNotifications,
                StringTable = message.StringTable,
                NotificationData = message.NotificationData.ConvertAll(static body =>
                    body.TryGetValue(out StatusChangeNotification? status)
                        ? new ExtensionObject(body.TypeId, status, copy: true)
                        : body)
            };
        }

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
                // A classic transfer can replace a materialized receipt on an Explicit or ordinary session.
                NotificationMessage typed = delivery.RequiresMaterializedNotifications
                    ? await delivery.MaterializeNotificationAsync(received, ct).ConfigureAwait(false)
                    : received;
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

        /// <summary>
        /// Detaches all pooled bodies before public or ordered delivery, even when one body is malformed.
        /// </summary>
        /// <param name="message">The received notification, which takes ownership of the detached values.</param>
        /// <exception cref="ServiceResultException">At least one notification could not be decoded.</exception>
        internal static void DetachDeferredBodies(NotificationMessage message)
        {
            ExtensionObject[]? owned = null;
            int failed = -1;
            for (int i = 0; i < message.NotificationData.Count; i++)
            {
                ExtensionObject body = message.NotificationData[i];
                if (body.DeferredBodyLength < 0)
                {
                    if (body.Encoding == ExtensionObjectEncoding.None)
                    {
                        failed = i;
                    }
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
                string path = $"NotificationData[{failed}]";
                throw new ServiceResultException(new NotificationConversionError(
                    new ServiceResultException(StatusCodes.BadDecodingError, $"{path} could not be decoded."), [path]));
            }
        }
    }
}
