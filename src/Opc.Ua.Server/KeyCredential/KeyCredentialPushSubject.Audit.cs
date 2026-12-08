// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The audit events of the KeyCredential push methods (OPC 10000-12 §8.6).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each audited method reports one event per call, on success and on failure (a denied
    /// call, a store that throws, and a call that MethodState rejects before the handler runs),
    /// as OPC 10000-4 §6.5.9 requires for a method that changes the state of the system. The
    /// ActionTimeStamp is when the call started.
    /// </para>
    /// <list type="bullet">
    /// <item><c>UpdateCredential</c>: KeyCredentialUpdatedAuditEventType (§8.6.9), with the
    /// ResourceUri of the credential. The CredentialSecret is not copied into the event.</item>
    /// <item><c>DeleteCredential</c>: KeyCredentialDeletedAuditEventType (§8.6.10), with the
    /// ResourceUri of the credential.</item>
    /// <item><c>CreateCredential</c>: Part 12 defines no type for it, so it raises an
    /// AuditUpdateMethodEventType event.</item>
    /// <item><c>GetEncryptingKey</c> only reads, so it is not audited (§6.5.9 makes that
    /// optional).</item>
    /// </list>
    /// <para>
    /// A call rejected before the handler runs has unvalidated arguments, so none is copied.
    /// </para>
    /// </remarks>
    public sealed partial class KeyCredentialPushSubject
    {
        private async ValueTask<CreateCredentialMethodStateResult> OnAuditedCreateCredentialAsync(
            NodeCallbackContext callContext,
            CreateCredentialMethodState method,
            NodeId objectId,
            string name,
            string resourceUri,
            string profileUri,
            ArrayOf<string> endpointUrls)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken ct = callContext.CancellationToken;

            DateTime started = DateTime.UtcNow;
            ArrayOf<Variant> arguments = ArrayOf.Wrapped(new[]
            {
                Variant.From(name),
                Variant.From(resourceUri),
                Variant.From(profileUri),
                Variant.From(endpointUrls)
            });
            CreateCredentialMethodStateResult result;
            try
            {
                result = await OnCreateCredentialAsync(
                    context, method, objectId, name, resourceUri, profileUri, endpointUrls, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAuditedFailure(ex, ct))
            {
                ReportCreateCredentialAudit(context, method, objectId, arguments, new ServiceResult(ex), started);
                throw;
            }
            ReportCreateCredentialAudit(context, method, objectId, arguments, result.ServiceResult, started);
            return result;
        }

        private async ValueTask<KeyCredentialUpdateMethodStateResult> OnAuditedUpdateCredentialAsync(
            NodeCallbackContext callContext,
            KeyCredentialUpdateMethodState method,
            NodeId objectId,
            string credentialId,
            ByteString credentialSecret,
            string certificateThumbprint,
            string securityPolicyUri)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken ct = callContext.CancellationToken;

            DateTime started = DateTime.UtcNow;
            ArrayOf<Variant> arguments = ArrayOf.Wrapped(new[]
            {
                Variant.From(credentialId),
                // the (possibly encrypted) secret never goes into an audit event
                Variant.From(AuditEvents.RedactedPrivateKey),
                Variant.From(certificateThumbprint),
                Variant.From(securityPolicyUri)
            });
            KeyCredentialUpdateMethodStateResult result;
            try
            {
                result = await OnUpdateCredentialAsync(
                    context, method, objectId, credentialId, credentialSecret, certificateThumbprint, securityPolicyUri, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAuditedFailure(ex, ct))
            {
                ReportUpdateCredentialAudit(context, method, objectId, arguments, new ServiceResult(ex), started);
                throw;
            }
            ReportUpdateCredentialAudit(context, method, objectId, arguments, result.ServiceResult, started);
            return result;
        }

        private async ValueTask<ServiceResult> OnAuditedDeleteCredentialAsync(
            NodeCallbackContext callContext,
            MethodCall call)
        {
            ISystemContext context = callContext.SystemContext;
            MethodState method = call.Method;
            NodeId objectId = call.ObjectId;
            CancellationToken ct = callContext.CancellationToken;
            DateTime started = DateTime.UtcNow;
            // read before the call: a successful delete removes the credential node
            string resourceUri = GetResourceUri(method);
            ServiceResult result;
            try
            {
                result = await OnDeleteCredentialAsync(
                    context, method, objectId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAuditedFailure(ex, ct))
            {
                ReportDeleteCredentialAudit(context, method, objectId, resourceUri, new ServiceResult(ex), started);
                throw;
            }
            ReportDeleteCredentialAudit(context, method, objectId, resourceUri, result, started);
            return result;
        }

        private static ValueTask OnCreateCredentialRejectedAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            ServiceResult error,
            CancellationToken ct)
        {
            ReportCreateCredentialAudit(context, method, objectId, default, error, DateTime.UtcNow);
            return default;
        }

        private static ValueTask OnUpdateCredentialRejectedAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            ServiceResult error,
            CancellationToken ct)
        {
            ReportUpdateCredentialAudit(context, method, objectId, default, error, DateTime.UtcNow);
            return default;
        }

        private static ValueTask OnDeleteCredentialRejectedAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            ServiceResult error,
            CancellationToken ct)
        {
            ReportDeleteCredentialAudit(context, method, objectId, GetResourceUri(method), error, DateTime.UtcNow);
            return default;
        }

        private static void ReportCreateCredentialAudit(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> arguments,
            ServiceResult? result,
            DateTime started)
        {
            if (GetAuditServer(context) is { Auditing: true } server)
            {
                server.ReportAuditMethodCallEvent(
                    context,
                    objectId,
                    method.NodeId,
                    arguments,
                    result,
                    static () => new AuditUpdateMethodEventState(null),
                    GetAuditLogger(context),
                    actionTimeStamp: started);
            }
        }

        private static void ReportUpdateCredentialAudit(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> arguments,
            ServiceResult? result,
            DateTime started)
        {
            if (GetAuditServer(context) is { Auditing: true } server)
            {
                string resourceUri = GetResourceUri(method);
                server.ReportAuditMethodCallEvent(
                    context,
                    objectId,
                    method.NodeId,
                    arguments,
                    result,
                    static () => new KeyCredentialUpdatedAuditEventState(null),
                    GetAuditLogger(context),
                    (auditContext, e) => e.SetChildValue(auditContext, BrowseNames.ResourceUri, resourceUri, false),
                    started);
            }
        }

        private static void ReportDeleteCredentialAudit(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string resourceUri,
            ServiceResult? result,
            DateTime started)
        {
            if (GetAuditServer(context) is { Auditing: true } server)
            {
                // DeleteCredential has no input arguments
                server.ReportAuditMethodCallEvent(
                    context,
                    objectId,
                    method.NodeId,
                    default,
                    result,
                    static () => new KeyCredentialDeletedAuditEventState(null),
                    GetAuditLogger(context),
                    (auditContext, e) => e.SetChildValue(auditContext, BrowseNames.ResourceUri, resourceUri, false),
                    started);
            }
        }

        /// <summary>
        /// A store or callback that throws fails the call item, so it is audited; a cancelled
        /// call is not.
        /// </summary>
        private static bool IsAuditedFailure(Exception ex, CancellationToken ct)
        {
            return ex is not OperationCanceledException || !ct.IsCancellationRequested;
        }

        private static IAuditEventServer? GetAuditServer(ISystemContext context)
        {
            return (context as ServerSystemContext)?.Server;
        }

        private static ILogger GetAuditLogger(ISystemContext context)
        {
            return context.Telemetry?.CreateLogger<KeyCredentialPushSubject>()
                ?? NullLogger<KeyCredentialPushSubject>.Instance;
        }

        private static string GetResourceUri(MethodState method)
        {
            return (method.Parent as KeyCredentialConfigurationState)?.ResourceUri?.Value ?? string.Empty;
        }
    }
}
