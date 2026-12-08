// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.State
{
    /// <summary>
    /// Tests for <see cref="NodeCallbackContextExtensions"/>.
    /// </summary>
    [TestFixture]
    [Category("NodeCallbackContext")]
    [Parallelizable]
    public class NodeCallbackContextExtensionsTests
    {
        [Test]
        public void SessionIdReturnsNullNodeIdWhenTheContextHasNoSession()
        {
            var callback = new NodeCallbackContext(new SystemContext(NUnitTelemetryContext.Create()));

            NodeId sessionId = callback.SessionId;

            Assert.That(sessionId.IsNull, Is.True);
        }

        [Test]
        public void SessionIdReturnsTheSystemContextSessionId()
        {
            var expected = new NodeId(42u);
            var systemContext = new SessionSystemContext(NUnitTelemetryContext.Create())
            {
                SessionId = expected
            };
            var callback = new NodeCallbackContext(systemContext);

            NodeId sessionId = callback.SessionId;

            Assert.That(sessionId, Is.EqualTo(expected));
        }
    }
}
