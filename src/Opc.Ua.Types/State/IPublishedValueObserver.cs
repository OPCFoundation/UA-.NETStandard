// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Follows each published value of a variable: it gets the value the monitored items get, before them, and
    /// learns when all of them were notified.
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
        /// <param name="value">The value the monitored items get, without the access check of a client.</param>
        /// <param name="order">
        /// Increases with each publication. A smaller one than before means that a later publication overtook this
        /// one: its value is not newer.
        /// </param>
        /// <returns>The publication for <see cref="OnValuePublished"/>, or null to skip that call.</returns>
        object? OnValuePublishing(BaseVariableState variable, DataValue value, long order);

        /// <summary>
        /// Called after all handlers. It must not throw.
        /// </summary>
        /// <param name="publication">The result of <see cref="OnValuePublishing"/>.</param>
        /// <param name="failed">Whether a handler failed, so the value has to be published again.</param>
        void OnValuePublished(object publication, bool failed);
    }
}
