// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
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
        ArrayOf<EndpointDescription> ISessionEstablishmentHost.GetEndpointDescriptions(string? endpointUrl)
        {
            return GetEndpointDescriptions(endpointUrl, BaseAddresses, default);
        }
    }
}
