// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Immutable request items captured before the listener's authentication middleware.
    /// </summary>
    internal sealed class WssRequestItemsSnapshot
    {
        /// <summary>
        /// The item entries safe to share with isolated authentication.
        /// </summary>
        internal Dictionary<object, object?> Items { get; } = [];

        /// <summary>
        /// Shares the snapshot between early startup filters and listener middleware.
        /// </summary>
        internal static WssRequestItemsSnapshot GetOrCreate(HttpContext context)
        {
            WssRequestItemsSnapshot? snapshot = context.Features.Get<WssRequestItemsSnapshot>();
            if (snapshot == null)
            {
                snapshot = new WssRequestItemsSnapshot();
                context.Features.Set(snapshot);
            }
            return snapshot;
        }

        /// <summary>
        /// Marks the start of authentication even when the caller does not publish a result.
        /// </summary>
        internal static void MarkAuthenticationAttempt(HttpContext context)
        {
            if (context.Features.Get<AuthenticationAttempt>() == null)
            {
                context.Features.Set(AuthenticationAttempt.Instance);
            }
        }

        /// <summary>
        /// Captures the initial metadata once, before a credential can add identity-specific state.
        /// </summary>
        internal static void Capture(HttpContext context)
        {
            WssRequestItemsSnapshot snapshot = GetOrCreate(context);
            if (snapshot.m_captured)
            {
                return;
            }
            snapshot.m_captured = true;

            // A host startup filter can run authentication before the listener middleware.
            if (!HasAuthenticationState(context) &&
                context.Features.Get<IAuthenticationFeature>() == null &&
                context.Features.Get<IItemsFeature>()?.Items is { } items)
            {
                foreach (KeyValuePair<object, object?> item in items.Where(CanShare))
                {
                    snapshot.Items.TryAdd(item.Key, item.Value);
                }
            }
        }

        /// <summary>
        /// Checks both middleware results and principals assigned directly by the host.
        /// </summary>
        internal static bool HasAuthenticationState(HttpContext context) =>
            context.Features.Get<AuthenticationAttempt>() != null ||
            context.Features.Get<IAuthenticateResultFeature>() != null ||
            context.User.Identities.Any(static identity => identity.IsAuthenticated);

        /// <summary>
        /// Checks whether an item can be shared without leaking mutable state.
        /// </summary>
        internal static bool CanShare(KeyValuePair<object, object?> item)
        {
            return (item.Key is Type || item.Key.GetType() == typeof(object) || IsImmutable(item.Key)) &&
                IsImmutable(item.Value);
        }

        /// <summary>
        /// Identifies scalar values safe to share between isolated requests and tickets.
        /// </summary>
        internal static bool IsImmutable(object? value)
        {
            return value is null or string or bool or char or byte or sbyte or short or ushort or int or uint
                or long or ulong or float or double or decimal
                or Guid or DateTime or DateTimeOffset or TimeSpan or Enum;
        }

        private bool m_captured;

        private sealed class AuthenticationAttempt
        {
            public static AuthenticationAttempt Instance { get; } = new();
        }
    }
}
#endif
