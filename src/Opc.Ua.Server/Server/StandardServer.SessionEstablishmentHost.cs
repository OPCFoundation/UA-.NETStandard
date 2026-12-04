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
    /// The session establishment host of the server: each member forwards to the
    /// protected (virtual) member of the same name, so the overrides of derived
    /// servers are what <see cref="SessionEstablishment"/> calls.
    /// </summary>
    public partial class StandardServer
    {
        /// <summary>
        /// Binds what this start created to session establishment: the server
        /// internal data just created and the certificate manager, message size and
        /// nonce length the server resolved before creating it.
        /// </summary>
        /// <param name="serverInternal">The server internal data of this start.</param>
        private void BindSessionEstablishment(ServerInternalData serverInternal)
        {
            m_sessionEstablishment.Bind(new SessionEstablishmentRuntime(
                serverInternal,
                CertificateManager,
                MessageContext.MaxMessageSize,
                m_minNonceLength));
        }

        /// <inheritdoc/>
        ValueTask<OperationContext> ISessionEstablishmentHost.ValidateRequestAsync(
            SecureChannelContext secureChannelContext,
            [NotNull] RequestHeader? requestHeader,
            RequestType requestType,
            RequestLifetime requestLifetime)
        {
            return ValidateRequestAsync(secureChannelContext, requestHeader, requestType, requestLifetime);
        }

        /// <inheritdoc/>
        void ISessionEstablishmentHost.OnRequestComplete(OperationContext context)
        {
            OnRequestComplete(context);
        }

        /// <inheritdoc/>
        ResponseHeader ISessionEstablishmentHost.CreateResponse(
            RequestHeader requestHeader,
            StatusCode statusCode)
        {
            return CreateResponse(requestHeader, statusCode);
        }

        /// <inheritdoc/>
        ServiceResultException ISessionEstablishmentHost.TranslateException(
            DiagnosticsMasks diagnosticsMasks,
            ArrayOf<string> preferredLocales,
            ServiceResultException e)
        {
            return TranslateException(diagnosticsMasks, preferredLocales, e);
        }

        /// <inheritdoc/>
        void ISessionEstablishmentHost.ReportAuditCertificateEvent(
            Certificate clientCertificate,
            Exception exception)
        {
            ReportAuditCertificateEvent(clientCertificate, exception);
        }

        /// <inheritdoc/>
        void ISessionEstablishmentHost.OnApplicationCertificateError(
            ByteString clientCertificate,
            ServiceResult result)
        {
            OnApplicationCertificateError(clientCertificate, result);
        }

        /// <inheritdoc/>
        SignatureData? ISessionEstablishmentHost.CreateSessionServerSignature(
            OperationContext context,
            Certificate instanceCertificate,
            Certificate? parsedClientCertificate,
            ByteString clientNonce,
            ByteString serverNonce)
        {
            return CreateSessionServerSignature(
                context,
                instanceCertificate,
                parsedClientCertificate,
                clientNonce,
                serverNonce);
        }

        /// <inheritdoc/>
        AdditionalParametersType? ISessionEstablishmentHost.CreateSessionProcessAdditionalParameters(
            ISession session,
            ExtensionObject additionalHeader)
        {
            return CreateSessionProcessAdditionalParameters(session, additionalHeader);
        }

        /// <inheritdoc/>
        AdditionalParametersType? ISessionEstablishmentHost.ActivateSessionProcessAdditionalParameters(
            ISession session,
            ExtensionObject additionalHeader)
        {
            return ActivateSessionProcessAdditionalParameters(session, additionalHeader);
        }

        /// <inheritdoc/>
        async ValueTask ISessionEstablishmentHost.SetSessionEndpointsAsync(
            CreateSessionResponse response,
            string? endpointUrl,
            CertificateEntry? serverCertificate,
            bool includeCertificate,
            bool includeCertificateChain,
            CancellationToken cancellationToken)
        {
            await m_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // return the application instance certificate for the server.
                if (includeCertificate)
                {
                    response.ServerCertificate = includeCertificateChain
                        ? serverCertificate!.GetEncodedChainBlob().ToByteString()
                        : serverCertificate!.Certificate.RawData.ToByteString();
                }

                // return the endpoints supported by the server.
                response.ServerEndpoints = GetEndpointDescriptions(endpointUrl, BaseAddresses, default);
            }
            finally
            {
                m_semaphoreSlim.Release();
            }
        }

        /// <inheritdoc/>
        ISecurityPolicyRegistry? ISessionEstablishmentHost.SecurityPolicyRegistry => SecurityPolicyRegistry;
    }
}
