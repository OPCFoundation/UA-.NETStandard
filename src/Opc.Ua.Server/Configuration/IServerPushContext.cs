// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The push state and services that the composed push components
    /// (<see cref="ServerCertificatePush"/>, <see cref="PushConfigurationApplyChanges"/>,
    /// <see cref="PushConfigurationTrustMaterial"/> and <see cref="ManagedApplicationPush"/>)
    /// share. <see cref="ServerPushConfiguration"/> implements it; the components never reach
    /// into a node manager.
    /// </summary>
    internal interface IServerPushContext
    {
        /// <summary>The server that hosts the push surface.</summary>
        IServerInternal Server { get; }

        /// <summary>The push logger.</summary>
        ILogger Logger { get; }

        /// <summary>The timer and clock source of the push surface.</summary>
        TimeProvider TimeProvider { get; }

        /// <summary>The application configuration whose certificates and trust lists are managed.</summary>
        ApplicationConfiguration Configuration { get; }

        /// <summary>The optional ServerConfiguration surface and host push policy.</summary>
        ServerConfigurationOptions Options { get; }

        /// <summary>The PushManagement transaction coordinator (OPC 10000-12 §7.10.2).</summary>
        IPushConfigurationTransactionCoordinator Coordinator { get; }

        /// <summary>The store for regenerated signing-request private keys (§7.10.10).</summary>
        IPendingCertificateKeyStore PendingKeyStore { get; }

        /// <summary>The signing-request key generator (§7.10.10).</summary>
        IPushCertificateKeyGenerator KeyGenerator { get; }

        /// <summary>The certificate groups of the managed configuration.</summary>
        IReadOnlyList<ServerCertificateGroup> CertificateGroups { get; }

        /// <summary>The rejected-certificate store, or <see langword="null"/> when none is configured.</summary>
        CertificateStoreIdentifier? RejectedStore { get; }

        /// <summary>
        /// The managed application's effects provider, or <see langword="null"/> for the hosting
        /// server's own ServerConfiguration.
        /// </summary>
        IApplicationConfigurationPushTarget? ApplicationPushTarget { get; }

        /// <summary>The endpoints whose certificates DeleteCertificate must not remove.</summary>
        ArrayOf<EndpointDescription> PushEndpoints { get; }

        /// <summary>The security policies of <see cref="PushEndpoints"/>.</summary>
        ISecurityPolicyRegistry? PushSecurityPolicies { get; }

        /// <summary>
        /// The context used for work that runs outside a client call (deferred effects, alarms).
        /// </summary>
        ISystemContext SystemContext { get; }

        /// <summary>
        /// The certificate-group alarms (OPC 10000-12 §7.8.3) re-evaluated after commits.
        /// </summary>
        CertificateAlarmScheduler AlarmScheduler { get; }

        /// <summary>
        /// Serializes the deferred ApplyChanges bookkeeping with rotation registration.
        /// </summary>
        Lock PendingApplyChangesLock { get; }

        /// <summary>
        /// Gets the token that trips when the push surface shuts down.
        /// </summary>
        /// <returns>
        /// <see langword="false"/> when shutdown has already started, so no new deferred work
        /// may be scheduled.
        /// </returns>
        bool TryGetShutdownToken(out CancellationToken shutdownToken);

        /// <summary>
        /// Runs deferred work owned by the push surface's lifetime.
        /// </summary>
        bool RunBackground(string operation, Func<CancellationToken, ValueTask> work);

        /// <summary>
        /// Resolves a certificate group, defaulting to the DefaultApplicationGroup.
        /// </summary>
        /// <exception cref="ServiceResultException">The group is unknown.</exception>
        ServerCertificateGroup VerifyGroupId(NodeId certificateGroupId);

        /// <summary>
        /// Resolves a certificate group and checks that it supports the certificate type.
        /// </summary>
        /// <exception cref="ServiceResultException">The group or type is invalid.</exception>
        ServerCertificateGroup VerifyGroupAndTypeId(NodeId certificateGroupId, NodeId certificateTypeId);

        /// <summary>
        /// Opens a group store through the application's scoped resolver when available.
        /// </summary>
        ICertificateStore OpenGroupStore(CertificateStoreIdentifier identifier);

        /// <summary>
        /// Checks the push decision through <see cref="IServerAuthorizationPolicy"/>.
        /// </summary>
        /// <exception cref="ServiceResultException">Access is denied.</exception>
        void AuthorizePush(ISystemContext context, bool requireEncryptedChannel);

        /// <summary>
        /// Checks the push decision through <see cref="IServerAuthorizationPolicy"/>, then the
        /// host push authorization.
        /// </summary>
        /// <exception cref="ServiceResultException">Access is denied.</exception>
        ValueTask AuthorizePushMutationAsync(
            ISystemContext context,
            bool requireEncryptedChannel,
            CancellationToken cancellationToken);

        /// <summary>
        /// Checks <paramref name="decision"/> through <see cref="IServerAuthorizationPolicy"/>,
        /// then the host push authorization.
        /// </summary>
        /// <exception cref="ServiceResultException">Access is denied.</exception>
        ValueTask AuthorizePushAsync(
            ISystemContext context,
            ServerAuthorizationDecision decision,
            CancellationToken cancellationToken);

        /// <summary>
        /// Refreshes every TransactionDiagnostics node from the coordinator snapshot.
        /// </summary>
        void UpdateTransactionDiagnostics(ISystemContext context);

        /// <summary>
        /// Adds a replaced certificate to the rotation collector of the running ApplyChanges
        /// call, if any.
        /// </summary>
        void RegisterPendingRotation(NodeId certificateType, Certificate oldCertificateWithKey);
    }
}
