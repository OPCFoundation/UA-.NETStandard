// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Moq;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;

namespace Opc.Ua.Machinery.Tests
{
    /// <summary>
    /// Supplies one live owner for direct, in-process result-transfer calls.
    /// </summary>
    internal sealed class MachineryTestSession
    {
        /// <summary>
        /// Registers the owner in the session manager returned by the server factory.
        /// </summary>
        public MachineryTestSession()
        {
            var session = new Mock<ISession>();
            session.SetupGet(value => value.Id).Returns(new NodeId("machinery-test-session", 1));
            m_session = session.Object;
            Factory = new OwnerSessionManagerFactory(m_session);
        }

        /// <summary>
        /// Gets the factory that exposes the owner as a live server session.
        /// </summary>
        public ISessionManagerFactory Factory { get; }

        /// <summary>
        /// Copies the node manager context with the registered session as its owner.
        /// </summary>
        public ServerSystemContext CreateContext(ServerSystemContext context)
        {
            return context.Copy(m_session);
        }

        /// <summary>
        /// Creates the ordinary session manager that also lists the direct-call owner.
        /// </summary>
        private sealed class OwnerSessionManagerFactory(ISession owner) : ISessionManagerFactory
        {
            /// <inheritdoc/>
            public SessionManager Create(
                IServerInternal server,
                ApplicationConfiguration configuration,
                TimeProvider timeProvider,
                Func<string, Certificate?> serverCertificateProvider)
            {
                return new OwnerSessionManager(server, configuration, timeProvider, owner);
            }
        }

        /// <summary>
        /// Keeps the direct-call owner visible to the result-transfer lifetime checks, which list the sessions.
        /// </summary>
        private sealed class OwnerSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider timeProvider,
            ISession owner)
            : SessionManager(server, configuration, timeProvider)
        {
            /// <inheritdoc/>
            public override IList<ISession> GetSessions()
            {
                IList<ISession> sessions = base.GetSessions();
                sessions.Add(owner);
                return sessions;
            }
        }

        /// <summary>The registered transfer owner.</summary>
        private readonly ISession m_session;
    }
}
