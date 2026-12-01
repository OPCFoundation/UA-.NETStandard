// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;
#if !NET9_0_OR_GREATER
using System.Runtime.InteropServices;
#endif

namespace Opc.Ua.Server
{
    /// <summary>
    /// KeyCredential push binding of <see cref="ConfigurationNodeManager"/>. The certificate
    /// push methods (OPC 10000-12 §7.10.5-§7.10.10) are implemented by
    /// <see cref="ServerCertificatePush"/>, which the node manager composes.
    /// </summary>
    public partial class ConfigurationNodeManager
    {
        /// <inheritdoc/>
        public async ValueTask BindKeyCredentialPushAsync(
            KeyCredentialPushSubject subject,
            CancellationToken cancellationToken = default)
        {
            if (subject == null)
            {
                throw new ArgumentNullException(nameof(subject));
            }

            NodeState? node = FindPredefinedNode<NodeState>(
                KeyCredentialPushSubject.StandardConfigurationFolderNodeId) ??
                await Server.NodeManager
                    .FindNodeInAddressSpaceAsync(KeyCredentialPushSubject.StandardConfigurationFolderNodeId, cancellationToken)
                    .ConfigureAwait(false);

            if (node is not KeyCredentialConfigurationFolderState folder)
            {
                if (node is not BaseObjectState passiveNode)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeIdUnknown,
                        "The standard KeyCredentialConfiguration folder is not present.");
                }

                folder = new KeyCredentialConfigurationFolderState(passiveNode.Parent);
                folder.Create(SystemContext, passiveNode);
                passiveNode.Parent?.ReplaceChild(SystemContext, folder);
                await AddPredefinedNodeAsync(SystemContext, folder, cancellationToken)
                    .ConfigureAwait(false);
            }

            subject.ConfigureEncryption(m_configuration.CertificateManager);
            subject.ConfigurePushAuthorization(m_serverConfigurationOptions.PushAuthorization);
            await subject.BindAsync(
                    folder,
                    SystemContext,
                    (state, ct) => AddPredefinedNodeAsync(SystemContext, state, ct),
                    async (state, ct) => await DeleteNodeAsync(SystemContext, state.NodeId, ct).ConfigureAwait(false),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Records certificate push failures and pending signing-key recovery outcomes.
    /// </summary>
    internal static partial class ConfigurationNodeManagerLog
    {
        /// <summary>
        /// Reports failure to restore a pending key after a certificate upload fails.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.PendingCertificateKey, Level = LogLevel.Error,
            Message = "Could not restore a consumed pending signing key after the certificate upload failed.")]
        public static partial void PendingSigningKeyRestoreFailed(this ILogger logger, Exception exception);

        /// <summary>
        /// Records that recovery retained a newer pending key instead of restoring a superseded one.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.PendingCertificateKey + 1, Level = LogLevel.Debug,
            Message = "Pending signing key for {GroupId}/{TypeId} was superseded; the newer key was retained.")]
        public static partial void PendingSigningKeyWasSuperseded(this ILogger logger, NodeId groupId, NodeId typeId);

        /// <summary>
        /// Reports a certificate update failure without including private-key material.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.PendingCertificateKey + 2, Level = LogLevel.Error,
            Message = "UpdateCertificate failed for group {GroupId}, type {TypeId}, key format {PrivateKeyFormat}.")]
        public static partial void CertificateUpdateFailed(
            this ILogger logger, Exception exception, NodeId groupId, NodeId typeId, string? privateKeyFormat);
    }
}
