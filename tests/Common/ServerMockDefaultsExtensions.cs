// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Gives a mocked server the members a real server never returns <c>null</c> for. An
    /// unconfigured mock returns <c>null</c> for them.
    /// </summary>
    internal static class ServerMockDefaultsExtensions
    {
        /// <summary>
        /// Makes the mocked server return the clock, or the system clock when there is none.
        /// </summary>
        /// <typeparam name="T">The mocked server interface.</typeparam>
        /// <param name="server">The mocked server.</param>
        /// <param name="timeProvider">The clock, or <c>null</c> for the system clock.</param>
        /// <returns>The mocked server.</returns>
        public static Mock<T> WithServerDefaults<T>(this Mock<T> server, TimeProvider? timeProvider = null)
            where T : class, IServerContext
        {
            server.SetupGet(value => value.TimeProvider).Returns(timeProvider ?? TimeProvider.System);
            return server;
        }

        /// <summary>
        /// Makes the mocked server return the clock and empty historian and alias-name registries.
        /// A test that needs its own registry sets it up afterwards.
        /// </summary>
        /// <param name="server">The mocked server.</param>
        /// <param name="timeProvider">The clock, or <c>null</c> for the system clock.</param>
        /// <returns>The mocked server.</returns>
        public static Mock<IServerInternal> WithServerDefaults(
            this Mock<IServerInternal> server,
            TimeProvider? timeProvider = null)
        {
            // Created on first use, because the namespace table is usually set up later.
            var historians = new Lazy<HistorianProviderRegistry>(
                () => new HistorianProviderRegistry(server.Object.NamespaceUris ?? new NamespaceTable()));
            var aliasNames = new Lazy<AliasNameStoreRegistry>(() => new AliasNameStoreRegistry());
            server.SetupGet(value => value.HistorianRegistry).Returns(() => historians.Value);
            server.SetupGet(value => value.AliasNameStoreRegistry).Returns(() => aliasNames.Value);
            return server.WithServerDefaults<IServerInternal>(timeProvider);
        }
    }
}
