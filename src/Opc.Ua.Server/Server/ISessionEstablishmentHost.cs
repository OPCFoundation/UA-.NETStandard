// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The steps of session establishment that a server can override or that use its
    /// protected request handling: what <see cref="SessionEstablishment"/> calls back
    /// into the server for.
    /// </summary>
    /// <remarks>
    /// <see cref="StandardServer"/> implements this explicitly and forwards each member
    /// to its protected (virtual) member of the same name, so derived servers keep
    /// overriding those.
    /// </remarks>
    internal interface ISessionEstablishmentHost
    {
        /// <summary>
        /// Registers and validates a CreateSession or ActivateSession request.
        /// </summary>
        /// <exception cref="ServiceResultException">The request is rejected.</exception>
        ValueTask<OperationContext> ValidateRequestAsync(
            SecureChannelContext secureChannelContext,
            [NotNull] RequestHeader? requestHeader,
            RequestType requestType,
            RequestLifetime requestLifetime);

        /// <summary>
        /// Called when a validated request completes, whether it succeeded or not.
        /// </summary>
        void OnRequestComplete(OperationContext context);

        /// <summary>
        /// Creates the response header of a successful request.
        /// </summary>
        ResponseHeader CreateResponse(RequestHeader requestHeader, StatusCode statusCode);

        /// <summary>
        /// Translates the fault of a failed request for the client.
        /// </summary>
        ServiceResultException TranslateException(
            DiagnosticsMasks diagnosticsMasks,
            ArrayOf<string> preferredLocales,
            ServiceResultException e);

        /// <summary>
        /// Reports the audit event of a failed client certificate check.
        /// </summary>
        void ReportAuditCertificateEvent(Certificate clientCertificate, Exception exception);

        /// <summary>
        /// Decides about a failed client certificate check: throws to reject the
        /// CreateSession, returns to accept the error.
        /// </summary>
        void OnApplicationCertificateError(ByteString clientCertificate, ServiceResult result);

        /// <summary>
        /// Creates the server signature returned by CreateSession.
        /// </summary>
        SignatureData? CreateSessionServerSignature(
            OperationContext context,
            Certificate instanceCertificate,
            Certificate? parsedClientCertificate,
            ByteString clientNonce,
            ByteString serverNonce);

        /// <summary>
        /// Processes the additional header of a CreateSession request.
        /// </summary>
        AdditionalParametersType? CreateSessionProcessAdditionalParameters(
            ISession session,
            ExtensionObject additionalHeader);

        /// <summary>
        /// Processes the additional header of an ActivateSession request.
        /// </summary>
        AdditionalParametersType? ActivateSessionProcessAdditionalParameters(
            ISession session,
            ExtensionObject additionalHeader);

        /// <summary>
        /// Sets the ServerCertificate and ServerEndpoints of a CreateSession
        /// response. The server reads both under its own synchronization, so a
        /// certificate or endpoint update is not seen half applied.
        /// </summary>
        /// <param name="response">The response to complete.</param>
        /// <param name="endpointUrl">The endpoint url the client asked for.</param>
        /// <param name="serverCertificate">The certificate of the endpoint.</param>
        /// <param name="includeCertificate">
        /// Whether the response carries the certificate (the endpoint requires encryption).
        /// </param>
        /// <param name="includeCertificateChain">
        /// Whether the certificate is sent with its issuer chain.
        /// </param>
        /// <param name="cancellationToken">Cancels the request.</param>
        ValueTask SetSessionEndpointsAsync(
            CreateSessionResponse response,
            string? endpointUrl,
            CertificateEntry? serverCertificate,
            bool includeCertificate,
            bool includeCertificateChain,
            CancellationToken cancellationToken);

        /// <summary>
        /// The security policy registry the server advertises its endpoints with.
        /// It is read on each request, like the endpoints, so the certificate
        /// CreateSession returns for a None endpoint is the one its user token
        /// policies advertise.
        /// </summary>
        ISecurityPolicyRegistry? SecurityPolicyRegistry { get; }
    }
}
