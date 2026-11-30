// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
    /// Each audited method reports one event when it returns, on success and on failure
    /// (including a denied call), as OPC 10000-4 §6.5.9 requires for a method that changes
    /// the state of the system:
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
    /// </remarks>
    public sealed partial class KeyCredentialPushSubject
    {
        private async ValueTask<CreateCredentialMethodStateResult> OnAuditedCreateCredentialAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string name,
            string resourceUri,
            string profileUri,
            ArrayOf<string> endpointUrls,
            CancellationToken ct = default)
        {
            CreateCredentialMethodStateResult result = await OnCreateCredentialAsync(
                context, method, objectId, name, resourceUri, profileUri, endpointUrls, ct).ConfigureAwait(false);
            if (GetAuditServer(context) is { Auditing: true } server)
            {
                server.ReportAuditMethodCallEvent(
                    context,
                    objectId,
                    method.NodeId,
                    ArrayOf.Wrapped(new[]
                    {
                        Variant.From(name),
                        Variant.From(resourceUri),
                        Variant.From(profileUri),
                        Variant.From(endpointUrls)
                    }),
                    result.ServiceResult,
                    static () => new AuditUpdateMethodEventState(null),
                    GetAuditLogger(context));
            }
            return result;
        }

        private async ValueTask<KeyCredentialUpdateMethodStateResult> OnAuditedUpdateCredentialAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string credentialId,
            ByteString credentialSecret,
            string certificateThumbprint,
            string securityPolicyUri,
            CancellationToken ct = default)
        {
            KeyCredentialUpdateMethodStateResult result = await OnUpdateCredentialAsync(
                context, method, objectId, credentialId, credentialSecret, certificateThumbprint, securityPolicyUri, ct)
                .ConfigureAwait(false);
            if (GetAuditServer(context) is { Auditing: true } server)
            {
                string resourceUri = GetResourceUri(method);
                server.ReportAuditMethodCallEvent(
                    context,
                    objectId,
                    method.NodeId,
                    ArrayOf.Wrapped(new[]
                    {
                        Variant.From(credentialId),
                        // the (possibly encrypted) secret never goes into an audit event
                        Variant.From(AuditEvents.RedactedPrivateKey),
                        Variant.From(certificateThumbprint),
                        Variant.From(securityPolicyUri)
                    }),
                    result.ServiceResult,
                    static () => new KeyCredentialUpdatedAuditEventState(null),
                    GetAuditLogger(context),
                    (auditContext, e) => e.SetChildValue(auditContext, BrowseNames.ResourceUri, resourceUri, false));
            }
            return result;
        }

        private async ValueTask<ServiceResult> OnAuditedDeleteCredentialAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments,
            CancellationToken ct = default)
        {
            // read before the call: a successful delete removes the credential node
            string resourceUri = GetResourceUri(method);
            ServiceResult result = await OnDeleteCredentialAsync(
                context, method, objectId, inputArguments, outputArguments, ct).ConfigureAwait(false);
            if (GetAuditServer(context) is { Auditing: true } server)
            {
                server.ReportAuditMethodCallEvent(
                    context,
                    objectId,
                    method.NodeId,
                    inputArguments,
                    result,
                    static () => new KeyCredentialDeletedAuditEventState(null),
                    GetAuditLogger(context),
                    (auditContext, e) => e.SetChildValue(auditContext, BrowseNames.ResourceUri, resourceUri, false));
            }
            return result;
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
