// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Immutable request metadata captured before the listener's authentication middleware.
    /// </summary>
    /// <param name="Items">The metadata that can be copied into an isolated token request.</param>
    internal sealed record WssRequestItemsSnapshot(Dictionary<object, object?> Items)
    {
        /// <summary>
        /// Captures the initial metadata once, before a credential can add identity-specific state.
        /// </summary>
        internal static void Capture(HttpContext context)
        {
            if (context.Features.Get<WssRequestItemsSnapshot>() != null)
            {
                return;
            }

            var snapshot = new Dictionary<object, object?>();
            if (context.Features.Get<IItemsFeature>()?.Items is { } items)
            {
                foreach (KeyValuePair<object, object?> item in items)
                {
                    if (CanShare(item))
                    {
                        snapshot.Add(item.Key, item.Value);
                    }
                }
            }
            context.Features.Set(new WssRequestItemsSnapshot(snapshot));
        }

        /// <summary>
        /// Checks whether an item can cross the isolation boundary without sharing mutable state.
        /// </summary>
        internal static bool CanShare(KeyValuePair<object, object?> item)
        {
            return (item.Key is Type || item.Key.GetType() == typeof(object) || IsImmutable(item.Key)) &&
                IsImmutable(item.Value);
        }

        private static bool IsImmutable(object? value)
        {
            return value is null or string or bool or char or byte or sbyte or short or ushort or int or uint
                or long or ulong or float or double or decimal
                or Guid or DateTime or DateTimeOffset or TimeSpan or Enum;
        }
    }
}
#endif
