// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Identifies one logical owner of an all-events subscription: the binding of one monitored item to one
    /// node manager generation.
    /// </summary>
    /// <remarks>
    /// The instance is opaque. Compare it by reference, for example as the key of a weak table, and pass it
    /// unchanged to the node manager a call is forwarded to.
    /// </remarks>
    public sealed class AllEventsBinding
    {
        /// <summary>
        /// Creates a binding. Only the server creates bindings.
        /// </summary>
        internal AllEventsBinding()
        {
        }
    }
}
