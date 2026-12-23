// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Exposes the isolated WSS request to listener callbacks without replacing the caller's context.
    /// </summary>
    internal sealed class WssHttpContextAccessor : IHttpContextAccessor
    {
        private static readonly AsyncLocal<ContextHolder?> s_validationContext = new();
        private readonly HttpContextAccessor m_inner = new();

        /// <inheritdoc/>
        public HttpContext? HttpContext
        {
            get => s_validationContext.Value is { } validation ? validation.Context : m_inner.HttpContext;
            set
            {
                if (s_validationContext.Value is { } validation)
                {
                    validation.Context = value;
                }
                else
                {
                    m_inner.HttpContext = value;
                }
            }
        }

        /// <summary>
        /// Replaces the framework registration only when no external accessor can escape isolation.
        /// </summary>
        internal static void Configure(IServiceCollection services)
        {
            services.AddHttpContextAccessor();
            int accessorIndex = -1;
            for (int i = 0; i < services.Count; i++)
            {
                ServiceDescriptor descriptor = services[i];
                if (!typeof(IHttpContextAccessor).IsAssignableFrom(descriptor.ServiceType))
                {
                    continue;
                }

                // An instance or factory may already have handed callbacks the original accessor.
                // Leave it intact for other endpoints; WSS bearer validation requires our isolated accessor.
                if (descriptor.ServiceType != typeof(IHttpContextAccessor) ||
                    accessorIndex >= 0 || descriptor.IsKeyedService ||
                    descriptor.ImplementationType != typeof(HttpContextAccessor))
                {
                    return;
                }
                accessorIndex = i;
            }
            if (accessorIndex >= 0)
            {
                services[accessorIndex] = ServiceDescriptor.Singleton<IHttpContextAccessor, WssHttpContextAccessor>();
            }
        }

        /// <summary>
        /// Lifetime of the isolated context in the current async flow.
        /// </summary>
        internal sealed class ValidationContext : IDisposable
        {
            private readonly ContextHolder? m_previous = s_validationContext.Value;
            private readonly ContextHolder m_current;

            /// <summary>
            /// Activates the isolated request for callbacks in this async flow.
            /// </summary>
            internal ValidationContext(HttpContext context)
            {
                m_current = new ContextHolder(context);
                s_validationContext.Value = m_current;
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                m_current.Context = null;
                s_validationContext.Value = m_previous;
            }
        }

        private sealed class ContextHolder(HttpContext context)
        {
            public HttpContext? Context { get; set; } = context;
        }
    }
}
#endif
