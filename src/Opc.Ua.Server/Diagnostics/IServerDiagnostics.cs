// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server, session and subscription diagnostics of OPC UA Part 5 §6.3.3-§6.3.6:
    /// the ServerDiagnosticsSummary, the SessionsDiagnosticsSummary and the session,
    /// session security and subscription diagnostics arrays and objects. Hosted by the
    /// server node manager (<see cref="IServerNodeManager.Diagnostics"/>).
    /// </summary>
    public interface IServerDiagnostics
    {
        /// <summary>
        /// True if diagnostics are currently enabled.
        /// </summary>
        bool DiagnosticsEnabled { get; }

        /// <summary>
        /// Sets the flag controlling whether diagnostics is enabled for the server.
        /// </summary>
        ValueTask SetDiagnosticsEnabledAsync(ServerSystemContext context, bool enabled, CancellationToken cancellationToken = default);

        /// <summary>
        /// Force out of band diagnostics update after a change of diagnostics variables.
        /// </summary>
        void ForceDiagnosticsScan();

        /// <summary>
        /// Creates the diagnostics node for the server.
        /// </summary>
        ValueTask CreateServerDiagnosticsAsync(
            ServerSystemContext systemContext,
            ServerDiagnosticsSummaryDataType diagnostics,
            NodeValueSimpleEventHandler updateCallback,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Creates the diagnostics node for a session.
        /// </summary>
        /// <remarks>
        /// A non-null <see cref="SessionDiagnosticsDataType.SessionId"/> in
        /// <paramref name="diagnostics"/> requests that id for the session (for example the
        /// id of a session restored from another replica of a redundant server set). An
        /// implementation may assign a different id, for example when the requested one is
        /// already in use; the returned id is the one assigned.
        /// </remarks>
        ValueTask<NodeId> CreateSessionDiagnosticsAsync(
            ServerSystemContext systemContext,
            SessionDiagnosticsDataType diagnostics,
            NodeValueSimpleEventHandler updateCallback,
            SessionSecurityDiagnosticsDataType securityDiagnostics,
            NodeValueSimpleEventHandler updateSecurityCallback,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Creates the diagnostics node for a subscription.
        /// </summary>
        ValueTask<NodeId> CreateSubscriptionDiagnosticsAsync(
            ServerSystemContext systemContext,
            SubscriptionDiagnosticsDataType diagnostics,
            NodeValueSimpleEventHandler updateCallback,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete the diagnostics node for a session.
        /// </summary>
        ValueTask DeleteSessionDiagnosticsAsync(ServerSystemContext systemContext, NodeId nodeId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete the diagnostics node for a subscription.
        /// </summary>
        ValueTask DeleteSubscriptionDiagnosticsAsync(ServerSystemContext systemContext, NodeId nodeId, CancellationToken cancellationToken = default);
    }
}
