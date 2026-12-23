// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A read-only view of the subscription manager of the server, for node managers,
    /// event handlers and diagnostics.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Sinks that receive these events must not block the thread.
    /// </para>
    /// <para>
    /// The server runs only a <see cref="SubscriptionManager"/>: the subscription services,
    /// the publish pipeline and the lifecycle (startup, shutdown, storage, session closing,
    /// condition refresh) are members of <see cref="SubscriptionManager"/>. A registered
    /// subscription manager of another type fails server startup.
    /// </para>
    /// </remarks>
    public interface ISubscriptionManager
    {
        /// <summary>
        /// Raised after a new subscription is created.
        /// </summary>
        event SubscriptionEventHandler SubscriptionCreated;

        /// <summary>
        /// Raised before a subscription is deleted.
        /// </summary>
        event SubscriptionEventHandler SubscriptionDeleted;

        /// <summary>
        /// Returns all of the subscriptions known to the subscription manager.
        /// </summary>
        /// <returns>A list of the subscriptions.</returns>
        IList<ISubscription> GetSubscriptions();

        /// <summary>
        /// Get the subscription with the specified id
        /// </summary>
        /// <param name="id">The id of the subscription</param>
        /// <param name="subscription">The subscription if found else null</param>
        /// <returns>True if found</returns>
        bool TryGetSubscription(uint id, [NotNullWhen(true)] out ISubscription? subscription);
    }

    /// <summary>
    /// The delegate for functions used to receive subscription related events.
    /// </summary>
    /// <param name="subscription">The subscription that was affected.</param>
    /// <param name="deleted">True if the subscription was deleted.</param>
    public delegate void SubscriptionEventHandler(ISubscription subscription, bool deleted);
}
