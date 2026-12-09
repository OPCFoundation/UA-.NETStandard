// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;

namespace Opc.Ua.Server.UserManagement
{
    /// <summary>
    /// Binds the standard <c>ServerConfiguration.UserManagement</c> object
    /// (NodeId i=24290) to an <see cref="IUserManagement"/> implementation
    /// using the source-generated typed proxies (<see cref="UserManagementState"/>,
    /// <see cref="AddUserMethodState"/>, <see cref="ModifyUserMethodState"/>,
    /// <see cref="RemoveUserMethodState"/>, <see cref="ChangePasswordMethodState"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every typed method state's <c>OnCall</c> delegate is wired through
    /// <see cref="RoleAuthorizationGate.CheckAdmin"/> for the admin methods
    /// (<c>AddUser</c>, <c>ModifyUser</c>, <c>RemoveUser</c>) and
    /// <see cref="RoleAuthorizationGate.CheckSelfUserName"/> for
    /// <c>ChangePassword</c> per Part 18 §5.2.
    /// </para>
    /// <para>
    /// On <see cref="IUserManagement.UserDeactivated"/>, the binding closes
    /// every active session and its subscriptions through the node manager's
    /// server to satisfy Part 18 §5.2.6 / §5.2.7.
    /// </para>
    /// </remarks>
    public sealed class UserManagementBinding : IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// Initializes the user provider, session teardown target and telemetry for the binding.
        /// </summary>
        private UserManagementBinding(
            IUserManagement userManagement,
            ISessionManager? sessionManager,
            IServerInternal server,
            ITelemetryContext? telemetry)
        {
            m_userManagement = userManagement;
            m_sessionManager = sessionManager;
            m_server = server;
            m_logger = telemetry?.CreateLogger<UserManagementBinding>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<UserManagementBinding>.Instance;
        }

        /// <summary>
        /// Resolves the typed <see cref="UserManagementState"/> in the
        /// <paramref name="nodeManager"/>'s predefined nodes, wires every
        /// typed <c>OnCall</c> delegate to <paramref name="userManagement"/>,
        /// keeps the <c>Users</c> property in sync, and closes sessions on
        /// <see cref="IUserManagement.UserDeactivated"/>. Returns the binding
        /// instance so the caller can asynchronously dispose it on server shutdown, or
        /// <c>null</c> if the standard <c>UserManagement</c> object is not
        /// present in the address space.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="nodeManager"/> is null.
        /// </exception>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="userManagement"/> is null.
        /// </exception>
        public static UserManagementBinding? Bind(
            AsyncCustomNodeManager nodeManager,
            IUserManagement userManagement,
            ISessionManager? sessionManager)
        {
            if (nodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }
            if (userManagement == null)
            {
                throw new ArgumentNullException(nameof(userManagement));
            }

            UserManagementState? state = nodeManager.FindPredefinedNode<UserManagementState>(
                new NodeId(Objects.UserManagement));
            if (state == null)
            {
                return null;
            }

            var binding = new UserManagementBinding(
                userManagement,
                sessionManager,
                nodeManager.Server,
                nodeManager.Server?.Telemetry);
            binding.Initialize(state);
            return binding;
        }

        /// <summary>
        /// Stops accepting notifications and user changes without blocking.
        /// Use <see cref="DisposeAsync"/> to drain already accepted teardown work.
        /// </summary>
        public void Dispose()
        {
            bool unsubscribe;
            lock (m_deactivationLock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                unsubscribe = m_activeUserChanges == 0;
            }
            if (unsubscribe)
            {
                m_userManagement.UserDeactivated -= OnUserDeactivated;
            }
        }

        /// <summary>
        /// Stops accepting work and awaits all accepted user changes and session teardown.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            Dispose();
            Task userChanges;
            lock (m_deactivationLock)
            {
                userChanges = m_userChangesDrained?.Task ?? Task.CompletedTask;
            }
            await userChanges.ConfigureAwait(false);

            Task deactivations;
            lock (m_deactivationLock)
            {
                deactivations = m_pendingDeactivations;
            }
            await deactivations.ConfigureAwait(false);
        }

        private void Initialize(UserManagementState state)
        {
            m_state = state;

            if (state.AddUser != null)
            {
                state.AddUser.OnCall = OnAuditedAddUserAsync;
                state.AddUser.OnCallValidationFailedAsync = OnUserManagementCallRejectedAsync;
            }
            if (state.ModifyUser != null)
            {
                state.ModifyUser.OnCall = OnAuditedModifyUserAsync;
                state.ModifyUser.OnCallValidationFailedAsync = OnUserManagementCallRejectedAsync;
            }
            if (state.RemoveUser != null)
            {
                state.RemoveUser.OnCall = OnAuditedRemoveUserAsync;
                state.RemoveUser.OnCallValidationFailedAsync = OnUserManagementCallRejectedAsync;
            }
            if (state.ChangePassword != null)
            {
                state.ChangePassword.OnCall = OnAuditedChangePasswordAsync;
                state.ChangePassword.OnCallValidationFailedAsync = OnUserManagementCallRejectedAsync;
            }

            SyncProperties();
            m_userManagement.UserDeactivated += OnUserDeactivated;
        }

        private void SyncProperties()
        {
            if (m_state == null)
            {
                return;
            }
            m_state.Users?.Value = ArrayOf.Wrapped(
                    System.Linq.Enumerable.ToArray(m_userManagement.SnapshotUsers()));
            m_state.PasswordLength?.Value = m_userManagement.PasswordLength;
            m_state.PasswordOptions?.Value = (uint)m_userManagement.PasswordOptions;
            m_state.PasswordRestrictions?.Value = m_userManagement.PasswordRestrictions
                ?? LocalizedText.Null;
        }

        // OPC 10000-18 defines no audit event type for user management, so every call is
        // audited with the AuditUpdateMethodEventType that OPC 10000-4 §6.5.9 requires for a
        // method that changes the state of the system, on success and on failure: a denied
        // call, a handler that throws, and a call that MethodState rejects before the handler
        // runs (missing or mistyped arguments; those arguments are not copied). Passwords are
        // never copied into the event: they are replaced by a null Variant, which keeps the
        // position of every other input argument. The ActionTimeStamp is when the call started.

        private async ValueTask<AddUserMethodStateResult> OnAuditedAddUserAsync(
            NodeCallbackContext callContext,
            AddUserMethodState method,
            NodeId objectId,
            string userName,
            string password,
            uint userConfiguration,
            string description)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            DateTime started = DateTime.UtcNow;
            AddUserMethodStateResult result;
            try
            {
                result = await OnAddUserAsync(
                    context, method, objectId, userName, password, userConfiguration, description, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAuditedFailure(ex, cancellationToken))
            {
                ReportAddUserAudit(new ServiceResult(ex));
                throw;
            }
            ReportAddUserAudit(result.ServiceResult);
            return result;

            void ReportAddUserAudit(ServiceResult? serviceResult)
            {
                if (m_server.Auditing)
                {
                    ReportAudit(context, method, objectId, serviceResult, started,
                        Variant.From(userName), s_redacted, Variant.From(userConfiguration), Variant.From(description));
                }
            }
        }

        private async ValueTask<ModifyUserMethodStateResult> OnAuditedModifyUserAsync(
            NodeCallbackContext callContext,
            ModifyUserMethodState method,
            NodeId objectId,
            string userName,
            bool modifyPassword,
            string password,
            bool modifyUserConfiguration,
            uint userConfiguration,
            bool modifyDescription,
            string description)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            DateTime started = DateTime.UtcNow;
            ModifyUserMethodStateResult result;
            try
            {
                result = await OnModifyUserAsync(
                    context, method, objectId, userName, modifyPassword, password, modifyUserConfiguration,
                    userConfiguration, modifyDescription, description, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAuditedFailure(ex, cancellationToken))
            {
                ReportModifyUserAudit(new ServiceResult(ex));
                throw;
            }
            ReportModifyUserAudit(result.ServiceResult);
            return result;

            void ReportModifyUserAudit(ServiceResult? serviceResult)
            {
                if (m_server.Auditing)
                {
                    ReportAudit(context, method, objectId, serviceResult, started,
                        Variant.From(userName), Variant.From(modifyPassword), s_redacted,
                        Variant.From(modifyUserConfiguration), Variant.From(userConfiguration),
                        Variant.From(modifyDescription), Variant.From(description));
                }
            }
        }

        private async ValueTask<RemoveUserMethodStateResult> OnAuditedRemoveUserAsync(
            NodeCallbackContext callContext,
            RemoveUserMethodState method,
            NodeId objectId,
            string userName)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            DateTime started = DateTime.UtcNow;
            RemoveUserMethodStateResult result;
            try
            {
                result = await OnRemoveUserAsync(
                    context, method, objectId, userName, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAuditedFailure(ex, cancellationToken))
            {
                ReportRemoveUserAudit(new ServiceResult(ex));
                throw;
            }
            ReportRemoveUserAudit(result.ServiceResult);
            return result;

            void ReportRemoveUserAudit(ServiceResult? serviceResult)
            {
                if (m_server.Auditing)
                {
                    ReportAudit(context, method, objectId, serviceResult, started, Variant.From(userName));
                }
            }
        }

        private async ValueTask<ChangePasswordMethodStateResult> OnAuditedChangePasswordAsync(
            NodeCallbackContext callContext,
            ChangePasswordMethodState method,
            NodeId objectId,
            string oldPassword,
            string newPassword)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            DateTime started = DateTime.UtcNow;
            ChangePasswordMethodStateResult result;
            try
            {
                result = await OnChangePasswordAsync(
                    context, method, objectId, oldPassword, newPassword, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAuditedFailure(ex, cancellationToken))
            {
                ReportChangePasswordAudit(new ServiceResult(ex));
                throw;
            }
            ReportChangePasswordAudit(result.ServiceResult);
            return result;

            void ReportChangePasswordAudit(ServiceResult? serviceResult)
            {
                if (m_server.Auditing)
                {
                    ReportAudit(context, method, objectId, serviceResult, started, s_redacted, s_redacted);
                }
            }
        }

        /// <summary>
        /// Audits a user management call that MethodState rejected before its handler ran. The
        /// arguments were not validated and may hold a password, so none is copied.
        /// </summary>
        private ValueTask OnUserManagementCallRejectedAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            ServiceResult error,
            CancellationToken cancellationToken)
        {
            if (m_server.Auditing)
            {
                ReportAudit(context, method, objectId, error, DateTime.UtcNow);
            }
            return default;
        }

        /// <summary>
        /// A handler that throws fails the call item, so it is audited; a cancelled call is not.
        /// </summary>
        private static bool IsAuditedFailure(Exception ex, CancellationToken cancellationToken)
        {
            return ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;
        }

        private void ReportAudit(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ServiceResult? result,
            DateTime started,
            params Variant[] inputArguments)
        {
            m_server.ReportAuditMethodCallEvent(
                context,
                objectId,
                method.NodeId,
                ArrayOf.Wrapped(inputArguments),
                result,
                static () => new AuditUpdateMethodEventState(null),
                m_logger,
                actionTimeStamp: started);
        }

        /// <summary>
        /// Stands in for a password in the input arguments of an audit event.
        /// </summary>
        private static readonly Variant s_redacted = Variant.Null;

        private async ValueTask<AddUserMethodStateResult> OnAddUserAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string userName,
            string password,
            uint userConfiguration,
            string description,
            CancellationToken cancellationToken)
        {
            await Task.Yield();

            var result = new AddUserMethodStateResult();
            ServiceResult auth = RoleAuthorizationGate.Check(context, ServerAuthorizationDecision.UserManagement);
            if (ServiceResult.IsBad(auth))
            {
                result.ServiceResult = auth;
                return result;
            }

            result.ServiceResult = m_userManagement.AddUser(
                userName, password, (UserConfigurationMask)userConfiguration, description);
            if (ServiceResult.IsGood(result.ServiceResult))
            {
                SyncProperties();
            }
            return result;
        }

        /// <summary>
        /// Applies authorized user changes and waits for any resulting session deactivation work.
        /// </summary>
        private async ValueTask<ModifyUserMethodStateResult> OnModifyUserAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string userName,
            bool modifyPassword,
            string password,
            bool modifyUserConfiguration,
            uint userConfiguration,
            bool modifyDescription,
            string description,
            CancellationToken cancellationToken)
        {
            await Task.Yield();

            var result = new ModifyUserMethodStateResult();
            ServiceResult auth = RoleAuthorizationGate.Check(context, ServerAuthorizationDecision.UserManagement);
            if (ServiceResult.IsBad(auth))
            {
                result.ServiceResult = auth;
                return result;
            }

            result.ServiceResult = await ExecuteUserChangeAsync(() =>
                m_userManagement.ModifyUser(
                    userName,
                    modifyPassword,
                    password,
                    modifyUserConfiguration,
                    (UserConfigurationMask)userConfiguration,
                    modifyDescription,
                    description,
                    RoleAuthorizationGate.GetUserIdentity(context)?.DisplayName)).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// Removes an authorized user's record and waits for any resulting session deactivation work.
        /// </summary>
        private async ValueTask<RemoveUserMethodStateResult> OnRemoveUserAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string userName,
            CancellationToken cancellationToken)
        {
            await Task.Yield();

            var result = new RemoveUserMethodStateResult();
            ServiceResult auth = RoleAuthorizationGate.Check(context, ServerAuthorizationDecision.UserManagement);
            if (ServiceResult.IsBad(auth))
            {
                result.ServiceResult = auth;
                return result;
            }

            result.ServiceResult = await ExecuteUserChangeAsync(() =>
                m_userManagement.RemoveUser(
                    userName, RoleAuthorizationGate.GetUserIdentity(context)?.DisplayName)).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ChangePasswordMethodStateResult> OnChangePasswordAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string oldPassword,
            string newPassword,
            CancellationToken cancellationToken)
        {
            await Task.Yield();

            var result = new ChangePasswordMethodStateResult();
            IUserIdentity? identity = RoleAuthorizationGate.GetUserIdentity(context);
            if (identity == null || string.IsNullOrEmpty(identity.DisplayName))
            {
                result.ServiceResult = new ServiceResult(StatusCodes.BadInvalidState,
                    new LocalizedText("ChangePassword requires a USERNAME identity token."));
                return result;
            }
            ServiceResult auth = RoleAuthorizationGate.CheckSelfUserName(context, identity.DisplayName);
            if (ServiceResult.IsBad(auth))
            {
                result.ServiceResult = auth;
                return result;
            }

            result.ServiceResult = m_userManagement.ChangePassword(
                identity.DisplayName, oldPassword, newPassword);
            if (ServiceResult.IsGood(result.ServiceResult))
            {
                SyncProperties();
            }
            return result;
        }

        /// <summary>
        /// Tracks an admitted user change through property synchronization and the session closures it triggers.
        /// </summary>
        private async ValueTask<ServiceResult> ExecuteUserChangeAsync(Func<ServiceResult> change)
        {
            lock (m_deactivationLock)
            {
                if (m_disposed)
                {
                    return new ServiceResult(StatusCodes.BadShutdown);
                }
                if (m_activeUserChanges++ == 0)
                {
                    m_userChangesDrained =
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            List<Task<ServiceResult>> deactivations = [];
            using var userChange = new NodeManagerAmbientScope<UserChangeDeactivations>(
                m_currentUserChange, new UserChangeDeactivations(deactivations));
            try
            {
                ServiceResult result;
                try
                {
                    result = change();
                    if (ServiceResult.IsGood(result))
                    {
                        SyncProperties();
                    }
                }
                finally
                {
                    Task<ServiceResult>[] pending;
                    lock (m_deactivationLock)
                    {
                        userChange.Dispose();
                        pending = [.. deactivations];
                        deactivations.Clear();
                    }
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }

                return result;
            }
            finally
            {
                TaskCompletionSource<bool>? drained = null;
                bool unsubscribe = false;
                lock (m_deactivationLock)
                {
                    if (--m_activeUserChanges == 0)
                    {
                        drained = m_userChangesDrained;
                        unsubscribe = m_disposed;
                    }
                }
                if (unsubscribe)
                {
                    m_userManagement.UserDeactivated -= OnUserDeactivated;
                }
                drained?.TrySetResult(true);
            }
        }

        /// <summary>
        /// Queues a deactivated user's session closures and associates them with the current user change.
        /// </summary>
        private void OnUserDeactivated(object? sender, UserDeactivatedEventArgs e)
        {
            ISessionManager? sessionManager = m_sessionManager ?? m_server.TryGetSessionManager();
            if (sessionManager == null || string.IsNullOrEmpty(e.UserName))
            {
                return;
            }
            lock (m_deactivationLock)
            {
                List<Task<ServiceResult>>? userChange =
                    NodeManagerAmbientScope<UserChangeDeactivations>.GetValue(m_currentUserChange).Deactivations;
                if (m_disposed && userChange == null)
                {
                    return;
                }
                Task<ServiceResult> pending = CloseUserSessionsAsync(
                    m_pendingDeactivations, sessionManager, e.UserName);
                m_pendingDeactivations = pending;
                userChange?.Add(pending);
            }
        }

        /// <summary>
        /// Closes the user's sessions and subscriptions after preceding deactivation work has finished.
        /// </summary>
        private async Task<ServiceResult> CloseUserSessionsAsync(
            Task previous,
            ISessionManager sessionManager,
            string userName)
        {
            // Event delivery is synchronous; do not enter server teardown under the queue lock.
            await Task.Yield();
            await previous.ConfigureAwait(false);
            ServiceResult result = ServiceResult.Good;
            try
            {
                foreach (ISession session in sessionManager.GetSessions())
                {
                    if (string.Equals(GetSessionUserName(session), userName, StringComparison.Ordinal))
                    {
                        try
                        {
                            // Counted in SessionAbortCount and audited as a server termination.
                            await m_server.TerminateSessionAsync(
                                session, deleteSubscriptions: true, m_logger, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            m_logger.FailedToCloseSessionSessionIdForDeactivated(ex, session.Id, userName);
                            result = new ServiceResult(StatusCodes.BadUnexpectedError);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                m_logger.ErrorClosingSessionsForDeactivatedUserUserName(ex, userName);
                result = new ServiceResult(StatusCodes.BadUnexpectedError);
            }
            return result;
        }

        /// <summary>
        /// Returns the UserManagement user name a session authenticated as, or null when the
        /// session did not log in with a USERNAME token. Other token types (issued tokens,
        /// certificates) can carry the same display name but are not UserManagement users.
        /// </summary>
        private static string? GetSessionUserName(ISession session)
        {
            if (session.IdentityToken is UserNameIdentityTokenHandler userNameToken)
            {
                return userNameToken.UserName;
            }
            IUserIdentity? identity = session.Identity;
            return identity?.TokenType == UserTokenType.UserName ? identity.DisplayName : null;
        }

        /// <summary>
        /// Carries the deactivations collected by an active synchronous user-change callback.
        /// </summary>
        /// <param name="Deactivations">The callback's task collection, or null for an ended scope.</param>
        private readonly record struct UserChangeDeactivations(List<Task<ServiceResult>>? Deactivations);

        private readonly IUserManagement m_userManagement;
        private readonly ISessionManager? m_sessionManager;

        /// <summary>
        /// Performs complete session and subscription teardown for deactivated users.
        /// </summary>
        private readonly IServerInternal m_server;
        private readonly ILogger m_logger;

        /// <summary>
        /// Protects admission, deactivation queue updates and shutdown-drain state.
        /// </summary>
        private readonly Lock m_deactivationLock = new();

        /// <summary>
        /// Associates synchronous deactivation notifications with the user change that raised them.
        /// </summary>
        // Ambient (keep): attributes the public, synchronous IUserManagement.UserDeactivated event to the change that
        // raised it.
        private readonly AsyncLocal<NodeManagerAmbientScope<UserChangeDeactivations>?> m_currentUserChange = new();
        private UserManagementState? m_state;

        /// <summary>
        /// Represents the tail of the serialized session-deactivation queue.
        /// </summary>
        private Task m_pendingDeactivations = Task.CompletedTask;

        /// <summary>
        /// Completes when all admitted user changes and their deactivation work have finished.
        /// </summary>
        private TaskCompletionSource<bool>? m_userChangesDrained;

        /// <summary>
        /// Counts user changes that must drain before event unsubscription and asynchronous disposal finish.
        /// </summary>
        private int m_activeUserChanges;
        private bool m_disposed;
    }

    /// <summary>
    /// Source-generated log messages for UserManagementBinding.
    /// </summary>
    internal static partial class UserManagementBindingLog
    {
        [LoggerMessage(EventId = ServerEventIds.UserManagementBinding + 0, Level = LogLevel.Warning,
            Message = "Failed to close session {SessionId} for deactivated user {UserName}.")]
        public static partial void FailedToCloseSessionSessionIdForDeactivated(
            this ILogger logger,
            Exception ex,
            NodeId sessionId,
            [UserIdentity] string userName);

        [LoggerMessage(EventId = ServerEventIds.UserManagementBinding + 1, Level = LogLevel.Error,
            Message = "Error closing sessions for deactivated user {UserName}.")]
        public static partial void ErrorClosingSessionsForDeactivatedUserUserName(
            this ILogger logger,
            Exception ex,
            [UserIdentity] string userName);
    }
}
