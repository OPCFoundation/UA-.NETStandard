// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using Microsoft.AspNetCore.Http;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Isolates the request visible to WSS authentication and authorization callbacks.
    /// Register this service when the listener uses a custom HTTP context accessor.
    /// </summary>
    public interface IWssRequestContextIsolation
    {
        /// <summary>
        /// Exposes <paramref name="context"/> to the listener's accessors, including any
        /// captured instances, without changing the caller's context in other async flows.
        /// Disposing the returned scope restores the previous context. Return <c>null</c>
        /// if the accessors cannot be isolated safely for this request.
        /// </summary>
        IDisposable? Enter(HttpContext context);
    }
}
#endif
