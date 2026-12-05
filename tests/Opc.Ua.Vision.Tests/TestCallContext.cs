// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Moq;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Builds the call context the tests pass when they invoke a bound method
    /// handler directly.
    /// </summary>
    internal static class TestCallContext
    {
        /// <summary>
        /// Creates a call context over a mocked system context.
        /// </summary>
        public static NodeCallbackContext Create()
        {
            return new NodeCallbackContext(Mock.Of<ISystemContext>());
        }
    }
}
