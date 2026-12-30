// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Moq;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Creates sessions the server runs for tests whose monitored items are mocks and that
    /// have no server of their own to create a session with.
    /// </summary>
    /// <remarks>
    /// A mocked <see cref="ISession"/> is an unknown session: the server grants it no
    /// notifications. The sessions here are real <see cref="Session"/> objects on a minimal
    /// server double, not registered with a session manager.
    /// </remarks>
    internal static class RuntimeSessions
    {
        /// <summary>
        /// Creates an activated session.
        /// </summary>
        /// <param name="effectiveIdentity">The effective identity, which the access checks use.</param>
        /// <param name="sessionId">The SessionId, by default <c>ns=0;i=1</c>.</param>
        /// <param name="endpoint">The endpoint, by default an unsecured opc.tcp endpoint.</param>
        /// <param name="secureChannelId">The id of the secure channel.</param>
        /// <returns>The session.</returns>
        public static Session Create(
            IUserIdentity? effectiveIdentity = null,
            NodeId? sessionId = null,
            EndpointDescription? endpoint = null,
            string secureChannelId = "test-channel")
        {
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.SetupGet(s => s.Telemetry).Returns(NUnitTelemetryContext.Create());
            server.SetupGet(s => s.NamespaceUris).Returns(new NamespaceTable());
            return TestSessions.Create(
                server.Object,
                new UserIdentity(),
                effectiveIdentity ?? new UserIdentity(),
                sessionId,
                endpoint,
                secureChannelId: secureChannelId);
        }
    }
}
