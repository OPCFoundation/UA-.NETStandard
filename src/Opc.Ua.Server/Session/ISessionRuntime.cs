// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The session state the server runtime relies on beyond the public <see cref="ISession"/>
    /// contract: the notification-authorization epoch and its commit boundary, credential expiry,
    /// rejected-request counters, the close claim, role-generation-checked activation, EphemeralKey
    /// use tracking, the endpoint accepted for the channel and the cached ClientUserId.
    /// </summary>
    /// <remarks>
    /// <see cref="Session"/> implements it. Every other <see cref="ISession"/> is served by
    /// <see cref="SessionRuntime.Of"/> with a runtime-owned adapter that provides the same
    /// members from the public contract, so no runtime path branches on the session type.
    /// </remarks>
    internal interface ISessionRuntime
    {
        /// <summary>
        /// The current notification-authorization epoch: one object for as long as the
        /// principal and grants stay equivalent, a new one when they change.
        /// </summary>
        NotificationAuthorization? NotificationAuthorization { get; }

        /// <summary>
        /// Captures the effective identity, epoch and ClientUserId of a request together.
        /// </summary>
        (IUserIdentity Identity, NotificationAuthorization? Authorization, string? ClientUserId)
            CaptureNotificationContext();

        /// <summary>
        /// Whether an epoch captured earlier is still the current one.
        /// </summary>
        bool IsNotificationAuthorizationCurrent(NotificationAuthorization? authorization);

        /// <summary>
        /// Runs a notification operation so that no identity commit overlaps it.
        /// </summary>
        /// <typeparam name="T">The operation's result type.</typeparam>
        T ExecuteNotificationOperation<T>(Func<T> operation);

        /// <summary>
        /// The endpoint accepted for the channel the session is bound to.
        /// </summary>
        EndpointDescription? BoundEndpointDescription { get; }

        /// <summary>
        /// The ClientUserId of the current identity (OPC 10000-5 6.4.3).
        /// </summary>
        string? ClientUserId { get; }

        /// <summary>
        /// Whether the credentials of the current identity have expired (OPC 10000-4 7.40.6).
        /// </summary>
        /// <param name="timeProvider">The clock of the caller. A <see cref="Session"/> uses
        /// its own, which comes from the same server.</param>
        bool HaveCredentialsExpired(TimeProvider timeProvider);

        /// <summary>
        /// Rejects a request other than CloseSession while the credentials of the current
        /// identity have expired, unless <see cref="ISession.ValidateRequest"/> already does.
        /// </summary>
        /// <param name="requestType">The request being admitted.</param>
        /// <param name="timeProvider">The clock of the caller.</param>
        /// <exception cref="ServiceResultException">BadIdentityTokenInvalid when the credentials
        /// have expired.</exception>
        void ValidateCredentials(RequestType requestType, TimeProvider timeProvider);

        /// <summary>
        /// Counts a request rejected after it was admitted as an error of the session.
        /// </summary>
        void UpdateRejectedRequestCounters(RequestType requestType, StatusCode statusCode);

        /// <summary>
        /// Claims the close of the session; <c>true</c> for the first caller only.
        /// </summary>
        bool TryClaimClose();

        /// <summary>
        /// Whether the session is closing or a close has claimed it.
        /// </summary>
        bool IsClosingOrClaimed { get; }

        /// <summary>
        /// Activates the session, marking the identity stale when the role configuration
        /// changed after <paramref name="expectedIdentityGeneration"/> was read.
        /// </summary>
        bool Activate(
            OperationContext context,
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity,
            ArrayOf<string> localeIds,
            Nonce serverNonce,
            long expectedIdentityGeneration);

        /// <summary>
        /// Marks the identity stale after a role configuration change and retires the
        /// notification epoch, so a refresh with the same grants starts a new one.
        /// </summary>
        void InvalidateIdentity();

        /// <summary>
        /// Takes the EphemeralKey an activation installed for a used key and has not yet
        /// returned, or <c>null</c>.
        /// </summary>
        EphemeralKeyType? TakeUnsentEphemeralKey();

        /// <summary>
        /// The EphemeralKey an ActivateSession response returns when no new policy was
        /// requested: the unsent replacement of a used key, or a new key when the session
        /// does not track key use.
        /// </summary>
        EphemeralKeyType? TakeReplacementEphemeralKey();

        /// <summary>
        /// Whether the session can create an EphemeralKey for the policy, checked before
        /// the working key is discarded.
        /// </summary>
        bool CanCreateEphemeralKey(string securityPolicyUri);

        /// <summary>
        /// Answers whether this session object is registered with the stock manager by
        /// token lookup; <c>false</c> when only the manager's session list can answer.
        /// </summary>
        bool TryGetRegistration(SessionManager manager, out bool registered);

        /// <summary>
        /// The server nonce of the last activation, or empty when the session has none
        /// the runtime can read.
        /// </summary>
        ByteString ServerNonceData { get; }

        /// <summary>
        /// Loads the continuation points mirrored for the session by earlier owners
        /// (redundant server sets).
        /// </summary>
        ValueTask LoadMirroredContinuationPointsAsync(NodeId sessionId, CancellationToken cancellationToken);
    }
}
