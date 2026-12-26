// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Selects when an alarm keeps a previous state as a condition branch.
    /// </summary>
    public enum AlarmBranchPolicy
    {
        /// <summary>
        /// The alarm has no branches: only its current state can be acknowledged.
        /// </summary>
        None,

        /// <summary>
        /// An active state that ends before it was acknowledged becomes a branch, which is removed once
        /// it is acknowledged and, if the alarm supports it, confirmed (Part 9 B.1.3).
        /// </summary>
        UnacknowledgedStates
    }
}
