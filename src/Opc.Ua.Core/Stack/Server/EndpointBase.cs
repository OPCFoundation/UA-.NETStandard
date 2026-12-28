// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua
{
    /// <summary>
    /// A base class for UA endpoints.
    /// </summary>
    public abstract partial class EndpointBase :
        IEndpointBase, ITransportListenerCallback, IResourceIsolationProviderSource, IRequestParkingPolicySource
    {
        /// <summary>
        /// Initializes the object when it is created by the WCF framework.
        /// </summary>
        protected EndpointBase()
        {
            SupportedServices = [];

            try
            {
                m_host = GetHostForContext();
                m_server = GetServerForContext();
                m_logger = MessageContext.Telemetry.CreateLogger(this);

                EndpointDescription = GetEndpointDescription();
            }
            catch (Exception e)
            {
                ServerError = new ServiceResult(e);
                EndpointDescription = null;

                m_host = null;
                m_server = null;
            }
        }

        /// <summary>
        /// Initializes the object when it is created directly.
        /// </summary>
        /// <param name="host">The host.</param>
        protected EndpointBase(IServiceHostBase host)
        {
            m_host = host ?? throw new ArgumentNullException(nameof(host));
            m_server = host.Server;
            m_logger = MessageContext.Telemetry.CreateLogger(this);

            SupportedServices = [];
        }

        /// <summary>
        /// Initializes the endpoint with a server instead of a host.
        /// </summary>
        protected EndpointBase(ServerBase server)
        {
            m_host = null;
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_logger = MessageContext.Telemetry.CreateLogger(this);

            SupportedServices = [];
        }

        /// <inheritdoc/>
        public IServerResourceIsolationProvider? ResourceIsolationProvider =>
            (m_server as IResourceIsolationProviderSource)?.ResourceIsolationProvider;

        /// <inheritdoc/>
        public IRequestParkingPolicy? RequestParkingPolicy =>
            (m_server as IRequestParkingPolicySource)?.RequestParkingPolicy;

        /// <inheritdoc/>
        public ValueTask<IServiceResponse> ProcessRequestAsync(
            SecureChannelContext secureChannelContext,
            IServiceRequest request,
            CancellationToken cancellationToken = default)
        {
            if (secureChannelContext == null)
            {
                throw new ArgumentNullException(nameof(secureChannelContext));
            }

            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            EndpointIncomingRequest incomingRequest;
            try
            {
                incomingRequest = new EndpointIncomingRequest(this, secureChannelContext, request);
            }
            catch (Exception e)
            {
                return new ValueTask<IServiceResponse>(CreateFault(request, e));
            }
            return incomingRequest.ProcessAsync(cancellationToken);
        }

        /// <summary>
        /// Trys to get the secure channel id for an AuthenticationToken.
        /// The ChannelId is known to the sessions of the Server.
        /// Each session has an AuthenticationToken which can be used to identify the session.
        /// </summary>
        /// <param name="authenticationToken">The AuthenticationToken from the RequestHeader</param>
        /// <param name="channelId">The Channel id</param>
        /// <returns>returns true if a channelId was found for the provided AuthenticationToken</returns>
        public bool TryGetSecureChannelIdForAuthenticationToken(
            NodeId authenticationToken,
            out uint channelId)
        {
            if (m_server == null)
            {
                channelId = 0;
                return false;
            }
            return m_server.TryGetSecureChannelIdForAuthenticationToken(
                authenticationToken,
                out channelId);
        }

        /// <inheritdoc/>
        public void ReportAuditOpenSecureChannelEvent(
            string globalChannelId,
            EndpointDescription endpointDescription,
            OpenSecureChannelRequest request,
            Certificate clientCertificate,
            Exception exception)
        {
            // trigger the reporting of AuditOpenSecureChannelEventType
            ServerForContext?.ReportAuditOpenSecureChannelEvent(
                globalChannelId,
                endpointDescription,
                request,
                clientCertificate,
                exception);
        }

        /// <inheritdoc/>
        public void ReportAuditCloseSecureChannelEvent(string globalChannelId, Exception exception)
        {
            // trigger the reporting of close AuditChannelEventType
            ServerForContext?.ReportAuditCloseSecureChannelEvent(globalChannelId, exception);
        }

        /// <inheritdoc/>
        public void ReportAuditCertificateEvent(
            Certificate clientCertificate,
            Exception exception)
        {
            // trigger the reporting of OpenSecureChannelAuditEvent
            ServerForContext?.ReportAuditCertificateEvent(clientCertificate, exception);
        }

        /// <summary>
        /// Tries to extract the trace details from the AdditionalParametersType.
        /// </summary>
        public static bool TryExtractActivityContextFromParameters(
            AdditionalParametersType parameters,
            out ActivityContext activityContext)
        {
            if (parameters == null)
            {
                activityContext = default;
                return false;
            }

            foreach (KeyValuePair item in parameters.Parameters)
            {
                if (item.Key != "SpanContext")
                {
                    continue;
                }
                // CS8600: Variant.TryGetStructure<T> uses [MaybeNullWhen(false)] on a non-nullable
                // T : IEncodeable out parameter. The value is only read inside the if-block where
                // the bool guarantees it was assigned a non-null value. Single-line suppression.
#pragma warning disable CS8600
                if (item.Value.TryGetStructure(out SpanContextDataType spanContext))
#pragma warning restore CS8600
                {
#if NET8_0_OR_GREATER
                    Span<byte> spanIdBytes = stackalloc byte[8];
                    Span<byte> traceIdBytes = stackalloc byte[16];
                    ((Guid)spanContext.TraceId).TryWriteBytes(traceIdBytes);
                    BitConverter.TryWriteBytes(spanIdBytes, spanContext.SpanId);
#else
                    byte[] spanIdBytes = BitConverter.GetBytes(spanContext.SpanId);
                    byte[] traceIdBytes = ((Guid)spanContext.TraceId).ToByteArray();
#endif
                    var traceId = ActivityTraceId.CreateFromBytes(traceIdBytes);
                    var spanId = ActivitySpanId.CreateFromBytes(spanIdBytes);
                    // TODO: should also come from header
                    const ActivityTraceFlags traceFlags = ActivityTraceFlags.None;
                    activityContext = new ActivityContext(traceId, spanId, traceFlags);
                    return true;
                }
                break;
            }

            activityContext = default;
            return false;
        }

        /// <summary>
        /// Asynchronously dispatches an incoming binary encoded request.
        /// </summary>
        /// <param name="incoming">Incoming request.</param>
        /// <param name="secureChannelContext">The secure channel context.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <exception cref="ServiceResultException"></exception>
        public virtual async Task<IServiceResponse> ProcessRequestAsync(
            IServiceRequest incoming,
            SecureChannelContext secureChannelContext,
            CancellationToken cancellationToken = default)
        {
            try
            {
                SetRequestContext(RequestEncoding.Binary);

                IServiceRequest request = OpenEnvelope(
                    incoming, secureChannelContext, out SecureChannelContext requestContext);

                // find service.
                if (!SupportedServices.TryGetValue(request.TypeId, out ServiceDefinition? service) ||
                    service == null)
                {
                    throw new ServiceResultException(StatusCodes.BadServiceUnsupported, Utils
                        .Format("'{0}' is an unrecognized service identifier.", request.TypeId));
                }
                using var requestLifetime = new RequestLifetime(cancellationToken);
                // invoke service.
                IServiceResponse response = await service
                    .InvokeAsync(request, requestContext, requestLifetime)
                    .ConfigureAwait(false);
                return CloseEnvelope(response, requestContext);
            }
            catch (Exception e)
            {
                // create fault.
                return CreateFault(incoming, e);
            }
        }

        /// <summary>
        /// Dispatches an incoming binary encoded request.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public virtual async Task<InvokeServiceResponseMessage> InvokeServiceAsync(
            InvokeServiceMessage request,
            SecureChannelContext secureChannelContext,
            CancellationToken cancellationToken)
        {
            IServiceRequest? serviceRequest = null;
            IServiceResponse? response = null;
            try
            {
                // check for bad data.
                if (request == null)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidArgument);
                }

                // set the request context.
                SetRequestContext(RequestEncoding.Binary);

                // decoding incoming message.
                if (request.InvokeServiceRequest == null)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidArgument);
                }

                serviceRequest = ServiceRequestDecoder.FromBinary(
                    request.InvokeServiceRequest,
                    MessageContext);

                // process the request.
                response = await ProcessRequestAsync(
                    secureChannelContext,
                    serviceRequest,
                    cancellationToken).ConfigureAwait(false);

                // encode the response.
                return new InvokeServiceResponseMessage
                {
                    InvokeServiceResponse = BinaryEncoder.EncodeMessage(response, MessageContext)
                };
            }
            catch (Exception e)
            {
                // create fault.
                ServiceFault fault = CreateFault(null, e);

                // encode the fault as a response.
                return new InvokeServiceResponseMessage
                {
                    InvokeServiceResponse = BinaryEncoder.EncodeMessage(fault, MessageContext)
                };
            }
            finally
            {
                // Return decoded request and response to their activator
                // pools for reuse. Both have been fully consumed: the
                // request by the service handler and the response by the
                // binary encoder.
                (serviceRequest as IPooledEncodeable)?.Reuse();
                (response as IPooledEncodeable)?.Reuse();
            }
        }

        /// <summary>
        /// Returns the host associated with the current context.
        /// </summary>
        /// <value>The host associated with the current context.</value>
        protected IServiceHostBase HostForContext => m_host ??= GetHostForContext();

        /// <summary>
        /// Returns the host associated with the current context.
        /// </summary>
        /// <returns>The host associated with the current context.</returns>
        /// <exception cref="ServiceResultException"></exception>
        protected static IServiceHostBase GetHostForContext()
        {
            throw new ServiceResultException(
                StatusCodes.BadInternalError,
                "The endpoint is not associated with a host that supports IServerHostBase.");
        }

        /// <summary>
        /// Gets the server object from the operation context.
        /// </summary>
        /// <value>The server object from the operation context.</value>
        protected IServerBase ServerForContext => m_server ??= GetServerForContext();

        /// <summary>
        /// Gets the server object from the operation context.
        /// </summary>
        /// <returns>The server object from the operation context.</returns>
        /// <exception cref="ServiceResultException"></exception>
        protected IServerBase GetServerForContext()
        {
            // get the server associated with the host.
            IServerBase server =
                HostForContext.Server
                ?? throw new ServiceResultException(
                    StatusCodes.BadInternalError,
                    "The endpoint is not associated with a server instance.");

            // check the server status.
            if (ServiceResult.IsBad(server.ServerError))
            {
                throw new ServiceResultException(server.ServerError);
            }

            return server;
        }

        /// <summary>
        /// Find the endpoint description for the endpoint.
        /// </summary>
        protected EndpointDescription? GetEndpointDescription()
        {
            return null;
        }

        /// <summary>
        /// Finds the service identified by the request type.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected ServiceDefinition FindService(ExpandedNodeId requestTypeId)
        {
            if (!SupportedServices.TryGetValue(requestTypeId, out ServiceDefinition? service) ||
                service == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadServiceUnsupported,
                    "'{0}' is an unrecognized service identifier.",
                    requestTypeId);
            }

            return service;
        }

        /// <summary>
        /// Takes the request of the Service out of a SessionlessInvoke envelope
        /// (OPC 10000-4 §6.3). From here on it is processed like one that was sent without
        /// the envelope, and the Service checks the caller itself.
        /// </summary>
        /// <param name="request">The received request.</param>
        /// <param name="secureChannelContext">The channel the request arrived on.</param>
        /// <param name="requestContext">The context to run the request with: that of the
        /// channel, or one that says what the envelope says about the request.</param>
        /// <returns>The request of the Service.</returns>
        /// <exception cref="ServiceResultException">The envelope is not accepted.</exception>
        private IServiceRequest OpenEnvelope(
            IServiceRequest request,
            SecureChannelContext secureChannelContext,
            out SecureChannelContext requestContext)
        {
            if (request is not SessionlessInvokeRequest envelope)
            {
                requestContext = secureChannelContext;
                return request;
            }

            if (ServerForContext is not ISessionlessInvokeServer server)
            {
                throw new ServiceResultException(StatusCodes.BadServiceUnsupported);
            }
            IServiceRequest serviceRequest = server.ValidateSessionlessInvoke(envelope, secureChannelContext);
            requestContext = secureChannelContext.ForRequest(envelope.LocaleIds, envelope.UrisVersion);
            return serviceRequest;
        }

        /// <summary>
        /// Puts the response of a Service whose request was sent in a SessionlessInvoke
        /// envelope in one as well. A ServiceFault is sent without it.
        /// </summary>
        /// <remarks>
        /// A Client that sent a urisVersion has the URIs, so they are left out (§6.3.2). That
        /// does not cover a table that changed while the Service ran: its response may use an
        /// index the Client does not know. The Service cannot be refused any more, so the
        /// response has the URIs then.
        /// </remarks>
        /// <param name="response">The response of the Service.</param>
        /// <param name="requestContext">The context <see cref="OpenEnvelope"/> returned for
        /// the request.</param>
        /// <returns>The response to send.</returns>
        private IServiceResponse CloseEnvelope(
            IServiceResponse response,
            SecureChannelContext requestContext)
        {
            if (requestContext?.SessionlessInvokeUrisVersion is not uint urisVersion ||
                response is null or ServiceFault)
            {
                return response!;
            }
            bool includeUris = urisVersion == 0 ||
                (ServerForContext is ISessionlessInvokeServer server && !server.IsCurrentUrisVersion(urisVersion));
            return new SessionlessInvokeResponse(response, includeUris);
        }

        /// <summary>
        /// Create a fault message
        /// </summary>
        /// <param name="request"></param>
        /// <param name="exception"></param>
        /// <returns></returns>
        protected ServiceFault CreateFault(IServiceRequest? request, Exception exception)
        {
            return CreateFault(m_logger, request, exception);
        }

        /// <summary>
        /// Creates a fault message.
        /// </summary>
        /// <param name="logger">A contextual logger to log to</param>
        /// <param name="request">The request.</param>
        /// <param name="exception">The exception.</param>
        /// <returns>A fault message.</returns>
        public static ServiceFault CreateFault(ILogger logger, IServiceRequest? request, Exception exception)
        {
            return CreateFault(logger, request, exception, requestHandle: 0);
        }

        /// <summary>
        /// Creates a fault message.
        /// </summary>
        /// <param name="logger">A contextual logger to log to</param>
        /// <param name="request">The request, or <c>null</c> if it could not be decoded.</param>
        /// <param name="exception">The exception.</param>
        /// <param name="requestHandle">The RequestHandle to echo when <paramref name="request"/>
        /// is <c>null</c>, for example as read by <see cref="RequestHandleReader"/> from a
        /// message that could not be decoded (OPC 10000-4 §7.33); 0 if it is unknown.</param>
        /// <returns>A fault message.</returns>
        internal static ServiceFault CreateFault(
            ILogger logger,
            IServiceRequest? request,
            Exception exception,
            uint requestHandle)
        {
            DiagnosticsMasks diagnosticsMask = DiagnosticsMasks.ServiceNoInnerStatus;

            var fault = new ServiceFault();

            fault.ResponseHeader.Timestamp = DateTime.UtcNow;
            fault.ResponseHeader.RequestHandle = request?.RequestHeader?.RequestHandle ?? requestHandle;

            if (request?.RequestHeader != null)
            {
                diagnosticsMask = (DiagnosticsMasks)request.RequestHeader.ReturnDiagnostics;
            }

            ServiceResult result;
            if (exception is ServiceResultException sre)
            {
                result = new ServiceResult(sre);
                if (sre.StatusCode == StatusCodes.BadNoSubscription ||
                    sre.StatusCode == StatusCodes.BadSessionClosed ||
                    sre.StatusCode == StatusCodes.BadSecurityChecksFailed ||
                    sre.StatusCode == StatusCodes.BadCertificateInvalid ||
                    sre.StatusCode == StatusCodes.BadServerHalted)
                {
                    // Log debug instead of warning for expected disconnection scenarios
                    logger.EndpointBaseLogMessage0(result.StatusCode);
                }
                else if (sre.StatusCode == StatusCodes.BadUnexpectedError)
                {
                    logger.EndpointBaseLogMessage1(sre);
                }
                else
                {
                    logger.EndpointBaseLogMessage2(result.StatusCode);
                }
            }
            else
            {
                result = new ServiceResult(exception, StatusCodes.BadUnexpectedError);
                logger.EndpointBaseLogMessage3(exception, exception.Message);
            }

            fault.ResponseHeader.ServiceResult = result.Code;

            var stringTable = new StringTable();

            fault.ResponseHeader.ServiceDiagnostics = new DiagnosticInfo(
                result,
                diagnosticsMask,
                true,
                stringTable,
                logger);

            fault.ResponseHeader.StringTable = stringTable.ToArray();

            // Surface a server retry-after hint on the always-delivered
            // AdditionalHeader (independent of ReturnDiagnostics) so a cooperating
            // client can back off without requesting diagnostics.
            if (exception is ServerBusyException serverBusy &&
                serverBusy.RetryAfter.HasValue)
            {
                RetryAfterHeader.AttachTo(
                    fault.ResponseHeader,
                    serverBusy.RetryAfter.Value);
            }

            return fault;
        }

        /// <summary>
        /// Returns the message context used by the server associated with the endpoint.
        /// </summary>
        /// <value>The message context.</value>
        protected IServiceMessageContext MessageContext => m_server!.MessageContext;

        /// <summary>
        /// The activity source for incoming requests. Resolved once per telemetry
        /// context: the GetActivitySource extension walks the stack to find the
        /// calling assembly, which is too expensive to repeat for every request.
        /// </summary>
        private ActivitySource RequestActivitySource
        {
            get
            {
                ITelemetryContext telemetry = MessageContext.Telemetry;
                Tuple<ITelemetryContext, ActivitySource>? cached = m_activitySource;
                if (cached == null || !ReferenceEquals(cached.Item1, telemetry))
                {
                    cached = Tuple.Create(telemetry, telemetry.GetActivitySource());
                    m_activitySource = cached;
                }
                return cached.Item2;
            }
        }

        /// <summary>
        /// Returns the description for the endpoint
        /// </summary>
        /// <value>The endpoint description.</value>
        protected EndpointDescription? EndpointDescription { get; set; }

        /// <summary>
        /// Returns the error of the server.
        /// </summary>
        /// <value>The server error.</value>
        protected ServiceResult? ServerError { get; set; }

        /// <summary>
        /// The types of services known to the server.
        /// </summary>
        protected Dictionary<ExpandedNodeId, ServiceDefinition> SupportedServices { get; set; }

        /// <summary>
        /// Sets the request context for the thread.
        /// </summary>
        /// <param name="encoding">The encoding.</param>
        protected virtual void SetRequestContext(RequestEncoding encoding)
        {
        }

        /// <summary>
        /// Called when a new request is received by the endpoint.
        /// </summary>
        /// <param name="request">The request.</param>
        protected virtual void OnRequestReceived(IServiceRequest request)
        {
        }

        /// <summary>
        /// Called when a response sent via the endpoint.
        /// </summary>
        /// <param name="response">The response.</param>
        protected virtual void OnResponseSent(IServiceResponse response)
        {
        }

        /// <summary>
        /// Called when a response fault sent via the endpoint.
        /// </summary>
        /// <param name="fault">The fault.</param>
        protected virtual void OnResponseFaultSent(Exception fault)
        {
        }

        /// <summary>
        /// A delegate used to asynchronously dispatch incoming service requests.
        /// </summary>
        protected delegate ValueTask<IServiceResponse> InvokeService(
            IServiceRequest request,
            SecureChannelContext secureChannelContext,
            RequestLifetime requestLifetime);

        /// <summary>
        /// Logger for this and the inherited classes
        /// </summary>
#pragma warning disable IDE1006 // Naming Styles
        protected ILogger m_logger { get; } = LoggerUtils.Null.Logger;
#pragma warning restore IDE1006 // Naming Styles

        private IServiceHostBase? m_host;
        private IServerBase? m_server;
        private Tuple<ITelemetryContext, ActivitySource>? m_activitySource;
    }

    /// <summary>
    /// Source-generated log messages for EndpointBase.
    /// </summary>
    internal static partial class EndpointBaseLog
    {
        [LoggerMessage(EventId = CoreEventIds.EndpointBase + 0, Level = LogLevel.Debug,
            Message = "SERVER - Service Fault Occurred. Reason={StatusCode}")]
        public static partial void EndpointBaseLogMessage0(this ILogger logger, global::Opc.Ua.StatusCode statusCode);

        [LoggerMessage(EventId = CoreEventIds.EndpointBase + 1, Level = LogLevel.Warning,
            Message = "SERVER - Service Fault Occurred due to unexpected state")]
        public static partial void EndpointBaseLogMessage1(this ILogger logger, global::System.Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.EndpointBase + 2, Level = LogLevel.Warning,
            Message = "SERVER - Service Fault Occurred. Reason={StatusCode}")]
        public static partial void EndpointBaseLogMessage2(this ILogger logger, global::Opc.Ua.StatusCode statusCode);

        [LoggerMessage(EventId = CoreEventIds.EndpointBase + 3, Level = LogLevel.Error,
            Message = "SERVER - Unexpected Service Fault: {Message}")]
        public static partial void EndpointBaseLogMessage3(
            this ILogger logger,
            global::System.Exception? exception,
            [SensitiveText] string? message);
    }

}
