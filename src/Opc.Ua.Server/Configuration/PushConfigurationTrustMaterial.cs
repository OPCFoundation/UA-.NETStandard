// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Trust-material change propagation of the push surface: building
    /// <see cref="TrustListChangeEffect"/>s for affected TrustLists, applying them through the
    /// <see cref="IPushConfigurationTrustListEffectHandler"/> (OPC 10000-12 §7.10.9), and the
    /// certificate-change pump that re-enforces trust scopes on store changes. It owns the pump,
    /// its drain task and the self-notification flag; it never mutates certificate slots or
    /// transaction state.
    /// </summary>
    internal sealed class PushConfigurationTrustMaterial : IDisposable
    {
        /// <summary>
        /// Creates the trust-material component over <paramref name="context"/>.
        /// </summary>
        /// <param name="context">The shared push state.</param>
        /// <param name="effectHandler">Applies the §7.10.9 effects to the running server.</param>
        /// <param name="applications">
        /// The managed application's effects, or <see langword="null"/> for the hosting server.
        /// </param>
        public PushConfigurationTrustMaterial(
            IServerPushContext context,
            IPushConfigurationTrustListEffectHandler effectHandler,
            ManagedApplicationPush? applications)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            EffectHandler = effectHandler ?? throw new ArgumentNullException(nameof(effectHandler));
            m_applications = applications;
        }

        /// <summary>
        /// The handler that applies the §7.10.9 effects to channels and sessions.
        /// </summary>
        /// <remarks>Settable for tests that observe the effects.</remarks>
        internal IPushConfigurationTrustListEffectHandler EffectHandler { get; set; }

        /// <summary>
        /// The in-flight enforcement pass, completed when no pass is running.
        /// </summary>
        internal Task PumpTask
        {
            get
            {
                lock (m_context.PendingApplyChangesLock)
                {
                    return m_trustMaterialPumpTask;
                }
            }
        }

        /// <summary>
        /// Stops reacting to trust-material changes. A pass already in flight bails out on the
        /// shutdown token.
        /// </summary>
        public void Dispose()
        {
            m_trustMaterialPump?.Dispose();
            m_trustMaterialPump = null;
        }

        /// <summary>
        /// Releases the self-notification flag. Called last on teardown: a deferred apply that
        /// raced past cancellation may still write the flag from its own thread.
        /// </summary>
        internal void DisposeNotificationFlag()
        {
            m_selfTrustNotification.Dispose();
        }

        /// <summary>
        /// Stops further trust notifications and drains admitted target effects even when cancellation failed.
        /// Subscription disposal errors remain observable after the in-flight callback has returned.
        /// </summary>
        internal async Task StopAndDrainAsync()
        {
            ExceptionDispatchInfo? disposalError = null;
            try
            {
                m_trustMaterialPump?.Dispose();
            }
            catch (Exception error)
            {
                disposalError = ExceptionDispatchInfo.Capture(error);
            }
            Task pending = PumpTask;
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception error) when (disposalError != null)
            {
                throw new AggregateException(disposalError.SourceException, error);
            }
            disposalError?.Throw();
        }

        /// <summary>
        /// Maps the TrustList NodeIds committed by a transaction to the
        /// §7.10.9 post-<c>ApplyChanges</c> effect that must be applied to
        /// running SecureChannels or Sessions, using the certificate group
        /// each TrustList belongs to. TrustLists that do not map to a known
        /// server certificate group are ignored.
        /// </summary>
        internal List<TrustListChangeEffect> BuildTrustListEffects(ArrayOf<NodeId> affectedTrustLists)
        {
            var effects = new List<TrustListChangeEffect>();
            if (affectedTrustLists.Count == 0)
            {
                return effects;
            }

            foreach (NodeId trustListId in affectedTrustLists)
            {
                if (trustListId.IsNull)
                {
                    continue;
                }

                foreach (ServerCertificateGroup certGroup in m_context.CertificateGroups)
                {
                    if (!Utils.IsEqual(certGroup.EffectiveTrustListId, trustListId))
                    {
                        continue;
                    }

                    effects.Add(CreateTrustListEffect(certGroup));
                    break;
                }
            }

            return effects;
        }

        /// <summary>
        /// Maps trust-list scopes to the §7.10.9 effects on the server's
        /// certificate groups, mirroring <see cref="BuildTrustListEffects"/>
        /// (which maps committed TrustList NodeIds instead of scopes).
        /// </summary>
        internal List<TrustListChangeEffect> BuildTrustListEffectsForScopes(
            IEnumerable<TrustListIdentifier> scopes)
        {
            // A null scope in the input matches no group and simply drops out.
            var requested = new HashSet<TrustListIdentifier>(
                scopes.Where(static scope => scope != null));

            var effects = new List<TrustListChangeEffect>();
            foreach (ServerCertificateGroup certGroup in m_context.CertificateGroups)
            {
                if (requested.Contains(GetGroupValidationScope(certGroup)))
                {
                    effects.Add(CreateTrustListEffect(certGroup));
                }
            }

            return effects;
        }

        /// <summary>
        /// The single source of truth for the certificate-group →
        /// trust-list-scope mapping used by both effect builders: the
        /// user-token group validates X.509 user identities
        /// (<see cref="TrustListIdentifier.Users"/>), the HTTPS group the
        /// HTTPS transport certificates
        /// (<see cref="TrustListIdentifier.Https"/>), every other group the
        /// peer application certificates
        /// (<see cref="TrustListIdentifier.Peers"/>).
        /// </summary>
        internal static TrustListIdentifier GetGroupValidationScope(
            ServerCertificateGroup certGroup)
        {
            if (certGroup.BrowseName == BrowseNames.DefaultUserTokenGroup)
            {
                return TrustListIdentifier.Users;
            }

            return certGroup.BrowseName == BrowseNames.DefaultHttpsGroup
                ? TrustListIdentifier.Https
                : TrustListIdentifier.Peers;
        }

        /// <summary>
        /// Builds the §7.10.9 effect for a certificate group from the shared
        /// scope mapping.
        /// </summary>
        private static TrustListChangeEffect CreateTrustListEffect(
            ServerCertificateGroup certGroup)
        {
            TrustListIdentifier scope = GetGroupValidationScope(certGroup);
            return new TrustListChangeEffect
            {
                TrustListId = certGroup.EffectiveTrustListId,
                CertificateGroupId = certGroup.NodeId,
                Kind = scope == TrustListIdentifier.Users
                    ? TrustListEffectKind.UserIdentityTrust
                    : TrustListEffectKind.SecureChannelTrust,
                ValidationScope = scope
            };
        }

        /// <summary>
        /// Notifies the certificate manager that the stores behind the
        /// committed TrustList scopes changed, deduplicating scopes so each
        /// is notified once. Failures are logged and never block the
        /// subsequent channel/session effects.
        /// </summary>
        internal void NotifyTrustMaterialChanged(List<TrustListChangeEffect> trustListEffects)
        {
            ICertificateManager? certificateManager = m_context.Configuration.CertificateManager;
            if (certificateManager == null)
            {
                return;
            }

            // Observers are invoked synchronously on the notifying thread, so
            // the thread-local flag marks exactly the events this call raises
            // about its own committed changes - a concurrent out-of-band
            // notification raised on another thread is never suppressed. The
            // enforcement pump skips the self-raised events: the deferred
            // apply below already runs the precise committed-scope §7.10.9
            // sweep, and a second pump-driven sweep over the same scopes
            // would be redundant work.
            m_selfTrustNotification.Value = true;
            try
            {
                var notifiedScopes = new List<TrustListIdentifier>();
                foreach (TrustListChangeEffect effect in trustListEffects)
                {
                    TrustListIdentifier scope = effect.ValidationScope;
                    if (scope == null || notifiedScopes.Contains(scope))
                    {
                        continue;
                    }

                    notifiedScopes.Add(scope);
                    try
                    {
                        certificateManager.NotifyTrustListChanged(
                            scope,
                            trustChanged: true,
                            crlChanged: true);
                    }
                    catch (Exception ex)
                    {
                        m_context.Logger.TrustListChangeNotificationFailed(ex, scope.ToString());
                    }
                }
            }
            finally
            {
                m_selfTrustNotification.Value = false;
            }
        }

        /// <summary>
        /// Builds the effect context from the running server and applies the
        /// committed §7.10.9 TrustList effects through the injected
        /// <see cref="IPushConfigurationTrustListEffectHandler"/>. Shared by
        /// the <c>ApplyChanges</c> deferred apply and the origin-independent
        /// trust-material enforcement pump.
        /// </summary>
        internal ValueTask ApplyTrustListEffectsAsync(
            List<TrustListChangeEffect> trustListEffects,
            IReadOnlyList<ITransportListener> listeners,
            CancellationToken cancellationToken = default)
        {
            if (m_applications != null)
            {
                return m_applications.ApplyTrustChangesAsync(
                    trustListEffects.ToArrayOf(), cancellationToken);
            }

            IServerInternal server = m_context.Server;
            var context = new PushConfigurationTrustListEffectContext
            {
                Effects = trustListEffects,
                TransportListeners = listeners,
                SessionManager = server.SessionManager,
                CertificateValidator = m_context.Configuration.CertificateManager,
                // A server-initiated close carries no client OperationContext,
                // matching the SessionManager's own timeout-driven close path. A
                // session whose certificate is no longer trusted is closed because
                // of an error, so it is counted in SessionAbortCount and audited.
                CloseSessionAsync = (sessionId, deleteSubscriptions, ct) =>
                    server.TerminateSessionAsync(sessionId, deleteSubscriptions, m_context.Logger, ct)
            };

            return EffectHandler.ApplyAsync(context, cancellationToken);
        }

        /// <summary>
        /// Subscribes the trust-material enforcement pump to the certificate
        /// manager's change stream. Every
        /// <see cref="CertificateChangeKind.TrustListUpdated"/> or
        /// <see cref="CertificateChangeKind.CrlUpdated"/> for a well-known
        /// server scope — whatever wrote the stores — is coalesced into one
        /// §7.10.9 effect fan-out over the affected scopes. Sweeping is
        /// idempotent with the <c>ApplyChanges</c>-driven fan-out: a channel
        /// already faulted by one sweep is skipped by the other.
        /// </summary>
        internal void Subscribe()
        {
            ICertificateManager? certificateManager = m_context.Configuration.CertificateManager;
            if (certificateManager == null)
            {
                return;
            }

            m_trustMaterialPump ??= new CertificateChangePump<HashSet<TrustListIdentifier>>(
                evt => (evt.Kind
                    is CertificateChangeKind.TrustListUpdated
                    or CertificateChangeKind.CrlUpdated) &&
                    // Skip the notifications this surface raises about its
                    // own ApplyChanges commits (dispatched synchronously on
                    // the raising thread): the deferred apply already runs
                    // the precise committed-scope sweep.
                    !m_selfTrustNotification.Value,
                static (scopes, evt) =>
                {
                    // Union fold: a Users change must never be dropped
                    // because a Peers change arrived later in the burst.
                    scopes ??= [];
                    scopes.Add(evt.TrustList);
                    return scopes;
                },
                EnforceTrustMaterialScopesAsync,
                ex => m_context.Logger.TrustMaterialEnforcementFailed(ex),
                onPumpStateChanged: task =>
                {
                    // Track the drain task so shutdown can await an
                    // in-flight enforcement pass.
                    lock (m_context.PendingApplyChangesLock)
                    {
                        m_trustMaterialPumpTask = task ?? Task.CompletedTask;
                    }
                });

            m_trustMaterialPump.Subscribe(certificateManager.CertificateChanges);
        }

        /// <summary>
        /// The trust-material enforcement pump's processing pass: maps the
        /// coalesced scopes to §7.10.9 effects on the server's certificate
        /// groups and applies them to the running channels/Sessions. Scopes
        /// that do not correspond to a server certificate group (e.g.
        /// <see cref="TrustListIdentifier.Rejected"/> or custom trust lists)
        /// map to no effect and are ignored.
        /// </summary>
        private async ValueTask EnforceTrustMaterialScopesAsync(
            HashSet<TrustListIdentifier> scopes,
            CancellationToken cancellationToken)
        {
            if (!m_context.TryGetShutdownToken(out CancellationToken shutdownToken) ||
                (m_applications != null && !m_applications.IsServing))
            {
                return;
            }

            List<TrustListChangeEffect> effects = BuildTrustListEffectsForScopes(scopes);
            if (effects.Count == 0)
            {
                return;
            }

            IReadOnlyList<ITransportListener> listeners = m_applications == null
                ? (m_context.Server as ITransportListenerRegistryProvider)?.TransportListeners ?? []
                : [];

            // Propagate the shutdown token: a pass overlapping shutdown must
            // stop instead of sweeping listeners/sessions being torn down.
            await ApplyTrustListEffectsAsync(effects, listeners, shutdownToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Drains trust notifications admitted before handoff and holds later notifications for the serving attachment.
        /// </summary>
        internal PushConfigurationTrustHandoff PauseTrustEffects()
        {
            return new PushConfigurationTrustHandoff(m_trustMaterialPump?.PauseAfterPending());
        }

        private readonly IServerPushContext m_context;
        private readonly ManagedApplicationPush? m_applications;
        private CertificateChangePump<HashSet<TrustListIdentifier>>? m_trustMaterialPump;
        private Task m_trustMaterialPumpTask = Task.CompletedTask;
#pragma warning disable CA2213 // Disposed by DisposeNotificationFlag, last in the engine's teardown.
        private readonly ThreadLocal<bool> m_selfTrustNotification = new();
#pragma warning restore CA2213
    }

    /// <summary>
    /// Owns the trust notification cutoff until the worker chooses a serving attachment.
    /// </summary>
    internal sealed class PushConfigurationTrustHandoff(
        CertificateChangePump<HashSet<TrustListIdentifier>>.DrainPause? pause)
    {
        /// <summary>
        /// Gets the completion of pre-cutoff trust effects.
        /// </summary>
        internal Task Drained => pause?.Drained ?? Task.CompletedTask;

        /// <summary>
        /// Releases deferred notifications only if an attachment can still serve.
        /// </summary>
        internal void Finish(bool serving)
        {
            pause?.Finish(serving);
        }
    }
}
