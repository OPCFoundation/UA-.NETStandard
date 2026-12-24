// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Opc.Ua.Bindings;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Opts trusted request metadata into isolated WSS bearer authentication.
    /// </summary>
    public static class WssAuthenticationMetadataExtensions
    {
        /// <summary>
        /// Captures a named immutable item for a bearer-prefix upgrade. Call from
        /// trusted middleware before any authentication middleware, not from an
        /// authentication callback. Other requests are left unchanged.
        /// </summary>
        /// <param name="context">The listener request.</param>
        /// <param name="name">The name of an existing entry in <see cref="HttpContext.Items"/>.</param>
        public static void CaptureWssPreAuthenticationItem(this HttpContext context, string name)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentException.ThrowIfNullOrEmpty(name);
            if (context.Features.Get<WssRequestItemsSnapshot>() == null &&
                !HttpsTransportListener.IsWssBearerUpgrade(context))
            {
                return;
            }
            if (WssRequestItemsSnapshot.HasAuthenticationState(context))
            {
                throw new InvalidOperationException("Capture WSS request metadata before authentication.");
            }
            if (!context.Items.TryGetValue(name, out object? value) ||
                !WssRequestItemsSnapshot.CanShare(new KeyValuePair<object, object?>(name, value)))
            {
                throw new InvalidOperationException("The WSS metadata item must exist and have an immutable value.");
            }

            WssRequestItemsSnapshot.GetOrCreate(context).Items[name] = value;
        }
    }
}
#endif
