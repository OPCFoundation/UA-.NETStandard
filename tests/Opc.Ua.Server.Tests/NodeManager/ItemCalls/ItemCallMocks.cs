// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Moq;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Keeps the mocks that receive the operations of mocked node managers one by one.
    /// </summary>
    /// <typeparam name="TCalls">The interface with one method per kind of operation.</typeparam>
    internal static class ItemCallMocks<TCalls>
        where TCalls : class
    {
        /// <summary>
        /// Gets the mock that belongs to the mock of a node manager.
        /// </summary>
        /// <param name="mock">The mock of the node manager.</param>
        /// <param name="calls">The mock that receives the single operations.</param>
        /// <returns>Whether the mock was created by this call.</returns>
        public static bool GetOrCreate(Mock mock, out Mock<TCalls> calls)
        {
            if (s_mocks.TryGetValue(mock, out calls!))
            {
                return false;
            }
            calls = new Mock<TCalls>(mock.Behavior);
            s_mocks.Add(mock, calls);
            return true;
        }

        private static readonly ConditionalWeakTable<Mock, Mock<TCalls>> s_mocks = new();
    }
}
