// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using Microsoft.AspNetCore.Authentication;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Opts a custom authentication handler into validating OpenAPI WebSocket bearer offers.
    /// Built-in JWT bearer handlers do not need to implement this contract.
    /// </summary>
    public interface IWssBearerTokenHandler : IAuthenticationHandler
    {
        /// <summary>
        /// Returns true only if this handler validated the exact token, including its lifetime,
        /// during the current authentication attempt. A saved token alone is not proof.
        /// </summary>
        /// <param name="accessToken">The token offered on the WebSocket upgrade.</param>
        /// <param name="expiresAt">The validated token deadline, not the lifetime of a saved ticket.</param>
        bool TryGetValidatedTokenExpiry(string accessToken, out DateTimeOffset expiresAt);
    }
}
#endif
