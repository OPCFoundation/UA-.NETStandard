// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;

namespace Opc.Ua.Client
{
    /// <summary>
    /// A service response was received, but its application values could not be delivered.
    /// This does not mean that a server-side change failed or that it is safe to retry.
    /// </summary>
    public sealed class ComplexTypeDeliveryException : Exception
    {
        /// <summary>
        /// Records the unmodified service outcome and the failing value paths.
        /// </summary>
        internal ComplexTypeDeliveryException(
            IServiceResponse response,
            ArrayOf<string> paths,
            Exception cause,
            ComplexValueOrigin? origin = null)
            : base($"Received {response.GetType().Name}, but local complex value delivery failed.", cause)
        {
            StatusCode = cause is ServiceResultException error ? error.StatusCode :
                cause is OperationCanceledException ? StatusCodes.BadRequestCancelledByClient :
                StatusCodes.BadDecodingError;
            Response = response;
            Paths = paths;
            Origin = origin;
        }

        /// <summary>
        /// Gets the local failure code, not a service rejection that could trigger a retry.
        /// </summary>
        public StatusCode StatusCode { get; }

        /// <summary>
        /// Gets the original response, including operation results and any server-assigned identifiers.
        /// </summary>
        public IServiceResponse Response { get; }

        /// <summary>
        /// Gets the application fields whose conversion could not complete.
        /// </summary>
        public ArrayOf<string> Paths { get; }

        /// <summary>
        /// Gets the cleanup outcome when a response contained undisclosed continuation points.
        /// </summary>
        public ServiceResult? CleanupResult { get; internal set; }

        /// <summary>
        /// Gets the non-owning origin to which cleanup of any returned resources must be pinned.
        /// </summary>
        internal ComplexValueOrigin? Origin { get; }

        /// <summary>
        /// Gets the number of input points consumed before the adapter took over the revised points.
        /// </summary>
        internal int AnsweredBrowsePoints => Response is BrowseNextResponse next ? next.Results.Count : 0;

        /// <summary>
        /// A method with an Uncertain result can still return outputs, including an owned file handle.
        /// </summary>
        internal bool TryGetCallResult([NotNullWhen(true)] out CallMethodResult? result)
        {
            result = Response is CallResponse call && call.Results.Count == 1 ? call.Results[0] : null;
            return result != null && StatusCode.IsNotBad(result.StatusCode);
        }
    }

    /// <summary>
    /// Carries conversion paths through the subscription engine's ordered error dispatch.
    /// </summary>
    internal sealed class NotificationConversionError(
        Exception cause, ArrayOf<string> paths, bool generationRetired = false)
        : ServiceResult(cause is ServiceResultException error ? error.StatusCode : StatusCodes.BadDecodingError, cause)
    {
        /// <summary>
        /// Gets the fields that could not be delivered.
        /// </summary>
        internal ArrayOf<string> Paths { get; } = paths;

        /// <summary>
        /// Whether transfer can recover this notification under a new authenticated generation.
        /// </summary>
        internal bool GenerationRetired { get; } = generationRetired;
    }

    /// <summary>
    /// Distinguishes a retired capture from a metadata-only cache reset on a live session.
    /// </summary>
    internal sealed class RetiredComplexValueOrigin()
        : ServiceResult(StatusCodes.BadInvalidState, new LocalizedText("The source generation has retired."));

    /// <summary>
    /// An ordered notification could not be delivered as a complete set of typed values.
    /// </summary>
    public sealed class ComplexTypeDeliveryFailedEventArgs : EventArgs
    {
        /// <summary>
        /// Records a failed delivery without claiming that the server failed to publish.
        /// </summary>
        internal ComplexTypeDeliveryFailedEventArgs(
            uint subscriptionId, NotificationMessage message, ServiceResult error,
            AcknowledgementHandle acknowledgement)
        {
            SubscriptionId = subscriptionId;
            Message = message;
            Error = error;
            Acknowledgement = acknowledgement;
        }

        /// <summary>
        /// Gets the physical subscription identifier.
        /// </summary>
        public uint SubscriptionId { get; }

        /// <summary>
        /// Gets the original message with the bodies the decoder was able to retain.
        /// </summary>
        public NotificationMessage Message { get; }

        /// <summary>
        /// Gets the local conversion error.
        /// </summary>
        public ServiceResult Error { get; }

        /// <summary>
        /// Gets the fields awaiting conversion, if the notification was retained and could be inspected.
        /// </summary>
        public ArrayOf<string> Paths => Error is NotificationConversionError error ? error.Paths : default;

        /// <summary>
        /// Gets the acknowledgement handle for the whole message, where supported.
        /// </summary>
        public AcknowledgementHandle Acknowledgement { get; }
    }
}
