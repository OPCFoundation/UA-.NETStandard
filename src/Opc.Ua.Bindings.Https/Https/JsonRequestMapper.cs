// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Helper that encodes <see cref="IServiceRequest"/> / <see cref="IServiceResponse"/>
    /// payloads in the OPC UA JSON wire format used by the HTTPS-JSON
    /// (<c>application/opcua+uajson</c>, OPC UA Part 6 §7.4.5) and WSS
    /// <c>opcua+uajson</c> (Part 6 §7.5.2) transport profiles.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The JSON message envelope is the standard <c>JsonEncoder.EncodeMessage</c>
    /// shape: the request/response encoded as an ExtensionObject (Part 6
    /// §5.4.9), i.e. a top-level object with the <c>UaTypeId</c> of the
    /// request/response followed by its fields inline (Part 6 §5.4.2.16). The compact
    /// (reversible) encoding flavour is mandatory per Part 6 §5.4.9 — the
    /// mapper enforces it via <see cref="JsonEncoderOptions.Compact"/>.
    /// </para>
    /// <para>
    /// Neither sub-protocol carries a UA Secure Conversation layer (per
    /// Part 6 §7.4.5 and §7.5.2.2), so the mapper is plain encode/decode
    /// against the wire stream; transport security is provided exclusively
    /// by the surrounding TLS connection. Callers are responsible for
    /// rejecting any non-<see cref="MessageSecurityMode.None"/> endpoint
    /// configuration before invoking the mapper.
    /// </para>
    /// </remarks>
    internal static class JsonRequestMapper
    {
        /// <summary>
        /// Decodes a single OPC UA service request from a JSON message body.
        /// </summary>
        /// <param name="body">
        /// The request body. May be a network stream; the entire payload up
        /// to end-of-stream is consumed.
        /// </param>
        /// <param name="context">
        /// The encoding context (namespace / server tables, quotas, telemetry).
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The decoded service request.</returns>
        /// <exception cref="ServiceResultException">
        /// Thrown with <see cref="StatusCodes.BadDecodingError"/> if the body
        /// is malformed or not a recognized OPC UA JSON service request.
        /// </exception>
        /// <exception cref="ArgumentNullException"><paramref name="body"/> is <c>null</c>.</exception>
        public static async ValueTask<IServiceRequest> DecodeRequestAsync(
            Stream body,
            IServiceMessageContext context,
            CancellationToken ct)
        {
            if (body == null)
            {
                throw new ArgumentNullException(nameof(body));
            }
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            byte[] payload = await ReadAllBoundedAsync(body, context.MaxMessageSize, ct)
                .ConfigureAwait(false);

            return DecodeRequest(payload, context);
        }

        /// <summary>
        /// Creates the ServiceFault for a JSON request that could not be decoded
        /// or processed. The RequestHandle is read from the payload, so the fault
        /// echoes it as OPC 10000-4 §7.33 recommends.
        /// </summary>
        /// <param name="logger">The logger for the fault.</param>
        /// <param name="payload">The UTF-8 encoded request, if it was read.</param>
        /// <param name="exception">The error to report.</param>
        /// <param name="context">The context the request is decoded with.</param>
        /// <returns>The fault response.</returns>
        internal static ServiceFault CreateFault(
            ILogger logger,
            byte[]? payload,
            Exception exception,
            IServiceMessageContext context)
        {
            return EndpointBase.CreateFault(
                logger,
                null,
                exception,
                payload == null ? 0 : RequestHandleReader.FromJson(payload, context));
        }

        /// <summary>
        /// Creates the ServiceFault for a message of the <c>opcua+openapi</c> sub-protocol
        /// that could not be decoded or processed, like
        /// <see cref="CreateFault(ILogger, byte[], Exception, IServiceMessageContext)"/>.
        /// </summary>
        /// <param name="logger">The logger for the fault.</param>
        /// <param name="payload">The UTF-8 encoded request.</param>
        /// <param name="hasEnvelope">Whether the request has the envelope of OPC 10000-6 G.3.</param>
        /// <param name="exception">The error to report.</param>
        /// <param name="context">The context the request is decoded with.</param>
        /// <returns>The fault response.</returns>
        internal static ServiceFault CreateOpenApiFault(
            ILogger logger,
            byte[] payload,
            bool hasEnvelope,
            Exception exception,
            IServiceMessageContext context)
        {
            return hasEnvelope
                ? EndpointBase.CreateFault(
                    logger,
                    null,
                    exception,
                    RequestHandleReader.FromOpenApiEnvelope(payload, context))
                : CreateFault(logger, payload, exception, context);
        }

        /// <summary>
        /// Decodes a single OPC UA service request from a JSON message payload.
        /// </summary>
        /// <param name="payload">The UTF-8 encoded message.</param>
        /// <param name="context">The encoding context.</param>
        /// <returns>The decoded service request.</returns>
        /// <exception cref="ServiceResultException">
        /// Thrown with <see cref="StatusCodes.BadDecodingError"/> if the payload
        /// is malformed or not a recognized OPC UA JSON service request.
        /// </exception>
        internal static IServiceRequest DecodeRequest(byte[] payload, IServiceMessageContext context)
        {
            try
            {
                return ServiceRequestDecoder.FromJson(payload, context);
            }
            catch (ServiceResultException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    ex,
                    "Failed to decode OPC UA JSON service request body.");
            }
        }

        /// <summary>
        /// Reads the entire <paramref name="body"/> into a byte array, bounding
        /// the buffered size by <paramref name="maxLength"/> (the UA
        /// <c>MaxMessageSize</c> quota) so an oversized or chunked / no-Content-Length
        /// body cannot exhaust memory before the decoder enforces the quota.
        /// A non-positive <paramref name="maxLength"/> disables the cap.
        /// </summary>
        /// <param name="body">The request body stream.</param>
        /// <param name="maxLength">Maximum number of bytes to buffer.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="ServiceResultException">
        /// Thrown with <see cref="StatusCodes.BadRequestTooLarge"/> when the body
        /// exceeds <paramref name="maxLength"/>.
        /// </exception>
        /// <exception cref="ArgumentNullException"><paramref name="body"/> is <c>null</c>.</exception>
        internal static async ValueTask<byte[]> ReadAllBoundedAsync(
            Stream body,
            int maxLength,
            CancellationToken ct)
        {
            if (body == null)
            {
                throw new ArgumentNullException(nameof(body));
            }

            using var buffer = new MemoryStream();
            byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                int read;
#if NET5_0_OR_GREATER
                while ((read = await body
                    .ReadAsync(rented.AsMemory(0, rented.Length), ct).ConfigureAwait(false)) > 0)
#else
                while ((read = await body
                    .ReadAsync(rented, 0, rented.Length, ct).ConfigureAwait(false)) > 0)
#endif
                {
                    if (maxLength > 0 && buffer.Length + read > maxLength)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadRequestTooLarge,
                            "Request body exceeds the configured MaxMessageSize ({0} bytes).",
                            maxLength);
                    }
#if NET5_0_OR_GREATER
                    await buffer.WriteAsync(rented.AsMemory(0, read), ct).ConfigureAwait(false);
#else
                    await buffer.WriteAsync(rented, 0, read, ct).ConfigureAwait(false);
#endif
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
            return buffer.ToArray();
        }

        /// <summary>
        /// Encodes a single OPC UA service response into JSON and writes the
        /// bytes to <paramref name="destination"/>.
        /// </summary>
        /// <param name="response">The service response to encode.</param>
        /// <param name="context">
        /// The encoding context (namespace / server tables, quotas).
        /// </param>
        /// <param name="destination">
        /// Destination stream the encoded JSON bytes are written to.
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="response"/> is <c>null</c>.</exception>
        public static async ValueTask EncodeResponseAsync(
            IServiceResponse response,
            IServiceMessageContext context,
            Stream destination,
            CancellationToken ct)
        {
            if (response == null)
            {
                throw new ArgumentNullException(nameof(response));
            }
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }

            byte[] encoded = EncodeResponse(response, context);
#if NET5_0_OR_GREATER
            await destination.WriteAsync(
                encoded.AsMemory(0, encoded.Length),
                ct).ConfigureAwait(false);
#else
            await destination.WriteAsync(encoded, 0, encoded.Length, ct)
                .ConfigureAwait(false);
#endif
        }

        /// <summary>
        /// Encodes a single OPC UA service response into JSON and returns the
        /// bytes as a freshly-allocated array.
        /// </summary>
        /// <param name="response">The service response to encode.</param>
        /// <param name="context">
        /// The encoding context (namespace / server tables, quotas).
        /// </param>
        /// <param name="openApiEnvelope">
        /// Whether to use the envelope of the OpenAPI mapping (OPC 10000-6 G.3) instead of
        /// the <c>UaTypeId</c>.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="response"/> is <c>null</c>.</exception>
        public static byte[] EncodeResponse(
            IServiceResponse response,
            IServiceMessageContext context,
            bool openApiEnvelope = false)
        {
            if (response == null)
            {
                throw new ArgumentNullException(nameof(response));
            }
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            try
            {
                return Encode(response, context, openApiEnvelope);
            }
            catch (ServiceResultException ex) when (
                ex.StatusCode == StatusCodes.BadEncodingLimitsExceeded &&
                response is not ServiceFault)
            {
                // A response beyond MaxMessageSize or another encoding limit is
                // reported to the client as a ServiceFault, like on the binary
                // channels, instead of failing the transport.
                var fault = new ServiceFault();
                fault.ResponseHeader.Timestamp = DateTime.UtcNow;
                fault.ResponseHeader.RequestHandle = response.ResponseHeader?.RequestHandle ?? 0;
                fault.ResponseHeader.ServiceResult = StatusCodes.BadResponseTooLarge;
                return Encode(fault, context, openApiEnvelope);
            }
        }

        private static byte[] Encode(
            IServiceResponse response,
            IServiceMessageContext context,
            bool openApiEnvelope)
        {
            if (openApiEnvelope)
            {
                return OpenApiMessageEnvelope.Encode(response, default, context);
            }
            using var memory = new MemoryStream();
            using (var encoder = new JsonEncoder(memory, context, JsonEncoderOptions.Compact))
            {
                encoder.EncodeMessage(response, response.TypeId);
            }
            return memory.ToArray();
        }
    }
}
