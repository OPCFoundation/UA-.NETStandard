// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The admission control that a CreateSession or ActivateSession request passes
    /// before it is validated.
    /// </summary>
    internal interface ISessionEstablishmentAdmission
    {
        /// <summary>
        /// Acquires the session-establishment permits, waiting for one where the
        /// rate limiter queues.
        /// </summary>
        /// <returns>A lease that MUST be disposed when the operation completes, or <c>null</c>.</returns>
        /// <exception cref="ServiceResultException">The server is too busy to admit the operation.</exception>
        ValueTask<IDisposable?> BeginSessionEstablishmentOrThrowAsync(
            SecureChannelContext channelContext,
            NodeId authenticationToken,
            RequestLifetime requestLifetime);
    }
}
