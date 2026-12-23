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
    internal sealed class WssHttpContextAccessor(IHttpContextAccessor inner) : IHttpContextAccessor
    {
        private static readonly object s_innerKey = new();
        private static readonly AsyncLocal<ContextHolder?> s_validationContext = new();

        /// <inheritdoc/>
        public HttpContext? HttpContext
        {
            get => s_validationContext.Value is { } validation ? validation.Context : inner.HttpContext;
            set
            {
                if (s_validationContext.Value is { } validation)
                {
                    validation.Context = value;
                }
                else
                {
                    inner.HttpContext = value;
                }
            }
        }

        /// <summary>
        /// Decorates the effective listener registration while preserving how its accessor is created.
        /// </summary>
        internal static void Configure(IServiceCollection services)
        {
            services.AddHttpContextAccessor();
            for (int i = services.Count - 1; i >= 0; i--)
            {
                ServiceDescriptor descriptor = services[i];
                if (descriptor.ServiceType != typeof(IHttpContextAccessor) || descriptor.IsKeyedService)
                {
                    continue;
                }

                services[i] = descriptor.ImplementationInstance is IHttpContextAccessor instance
                    ? ServiceDescriptor.KeyedSingleton(typeof(IHttpContextAccessor), s_innerKey, instance)
                    : descriptor.ImplementationFactory is { } factory
                        ? ServiceDescriptor.DescribeKeyed(
                            typeof(IHttpContextAccessor), s_innerKey, (provider, _) => factory(provider),
                            descriptor.Lifetime)
                        : ServiceDescriptor.DescribeKeyed(
                            typeof(IHttpContextAccessor), s_innerKey, descriptor.ImplementationType!,
                            descriptor.Lifetime);
                services.Insert(i + 1, ServiceDescriptor.Describe(
                    typeof(IHttpContextAccessor),
                    provider => new WssHttpContextAccessor(
                        provider.GetRequiredKeyedService<IHttpContextAccessor>(s_innerKey)),
                    descriptor.Lifetime));
                return;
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
