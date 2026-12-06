// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Binds a <see cref="KeyCredentialPushSubject"/> to the standard KeyCredentialConfiguration
    /// folder (OPC 10000-12 §8.6) of the node manager that hosts it. The binder only needs the
    /// host's node registration services and the push engine's certificate manager and host push
    /// authorization; it holds no state of its own.
    /// </summary>
    internal sealed class KeyCredentialPushBinder
    {
        /// <summary>
        /// Creates a binder for the folder hosted by <paramref name="host"/>.
        /// </summary>
        /// <param name="host">The node registration services of the hosting node manager.</param>
        /// <param name="engine">The push engine whose certificate manager and authorization apply.</param>
        public KeyCredentialPushBinder(IKeyCredentialPushHost host, ServerPushConfiguration engine)
        {
            m_host = host ?? throw new ArgumentNullException(nameof(host));
            m_engine = engine ?? throw new ArgumentNullException(nameof(engine));
        }

        /// <summary>
        /// Materializes the KeyCredentialConfiguration folder when needed and binds
        /// <paramref name="subject"/> to it.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="subject"/> is null.</exception>
        /// <exception cref="ServiceResultException">The standard folder is not present.</exception>
        public async ValueTask BindAsync(
            KeyCredentialPushSubject subject,
            CancellationToken cancellationToken)
        {
            if (subject == null)
            {
                throw new ArgumentNullException(nameof(subject));
            }

            ServerSystemContext context = m_host.SystemContext;
            NodeState? node = m_host.FindPredefinedNode(KeyCredentialPushSubject.StandardConfigurationFolderNodeId) ??
                await m_engine.Server.NodeManager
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
                folder.Create(context, passiveNode);
                passiveNode.Parent?.ReplaceChild(context, folder);
                await m_host.AddPredefinedNodeAsync(folder, cancellationToken)
                    .ConfigureAwait(false);
            }

            subject.ConfigureEncryption(m_engine.Configuration.CertificateManager);
            subject.ConfigurePushAuthorization(m_engine.Options.PushAuthorization);
            await subject.BindAsync(
                    folder,
                    context,
                    m_host.AddPredefinedNodeAsync,
                    m_host.DeleteNodeAsync,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        private readonly IKeyCredentialPushHost m_host;
        private readonly ServerPushConfiguration m_engine;
    }

    /// <summary>
    /// The node registration services a KeyCredential push host provides.
    /// </summary>
    internal interface IKeyCredentialPushHost
    {
        /// <summary>The host's system context.</summary>
        ServerSystemContext SystemContext { get; }

        /// <summary>Finds a node the host has registered.</summary>
        NodeState? FindPredefinedNode(NodeId nodeId);

        /// <summary>Registers a node subtree with the host.</summary>
        ValueTask AddPredefinedNodeAsync(NodeState node, CancellationToken cancellationToken);

        /// <summary>Removes a node subtree from the host.</summary>
        ValueTask DeleteNodeAsync(NodeState node, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Records certificate push failures and pending signing-key recovery outcomes.
    /// </summary>
    internal static partial class ServerConfigurationServiceLog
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
