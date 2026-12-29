// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Gives a mocked server a clock. An unconfigured mock returns <c>null</c>, which
    /// <see cref="IServerContext.TimeProvider"/> never does.
    /// </summary>
    internal static class ServerMockClockExtensions
    {
        /// <summary>
        /// Makes the mocked server return the clock, or the system clock when there is none.
        /// </summary>
        /// <typeparam name="T">The mocked server interface.</typeparam>
        /// <param name="server">The mocked server.</param>
        /// <param name="timeProvider">The clock, or <c>null</c> for the system clock.</param>
        /// <returns>The mocked server.</returns>
        public static Mock<T> WithClock<T>(this Mock<T> server, TimeProvider? timeProvider = null)
            where T : class, IServerContext
        {
            server.SetupGet(value => value.TimeProvider).Returns(timeProvider ?? TimeProvider.System);
            return server;
        }
    }
}
