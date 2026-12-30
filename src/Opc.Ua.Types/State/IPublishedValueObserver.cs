// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Follows each published value of a variable. It does not learn whether a client has the value.
    /// </summary>
    internal interface IPublishedValueObserver
    {
        /// <summary>
        /// The context to read the variable with.
        /// </summary>
        ISystemContext Context { get; }

        /// <summary>
        /// Called after the synchronous change handlers, which can change the value again, and before the
        /// asynchronous ones, to which the monitored items belong. It must not throw.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <param name="value">The value, read without the access check of a client.</param>
        /// <param name="order">
        /// Increases with each publication. A smaller one than before means that a later publication overtook this
        /// one: its value is not newer.
        /// </param>
        void OnValuePublishing(BaseVariableState variable, DataValue value, long order);

        /// <summary>
        /// Called after the change handlers returned or one failed, on the thread that publishes the value. The
        /// monitored items can still have it in a queue. It must not throw.
        /// </summary>
        void OnValuePublished();
    }
}
