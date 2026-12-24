// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Exposes the isolated WSS request to listener callbacks without replacing the caller's context.
    /// </summary>
    internal sealed class WssHttpContextAccessor(bool preserveFrameworkContext = false) :
        IHttpContextAccessor, IWssRequestContextIsolation
    {
        private static readonly AsyncLocal<ContextHolder?> s_validationContext = new();
        private static readonly AsyncLocal<ContextHolder?> s_requestContext = new();
        private static readonly HttpContextAccessor s_frameworkAccessor = new();

        /// <inheritdoc/>
        public HttpContext? HttpContext
        {
            get => s_validationContext.Value is { } validation
                ? validation.Context
                : s_requestContext.Value?.Context;
            set
            {
                if (s_validationContext.Value is { } validation)
                {
                    validation.Context = value;
                }
                else
                {
                    if (s_requestContext.Value is { } request)
                    {
                        request.Context = null;
                    }
                    s_requestContext.Value = value == null ? null : new ContextHolder(value, preserveFrameworkContext);
                }
            }
        }

        /// <summary>
        /// Runs ordinary middleware with a framework mirror owned by the same asynchronous flow.
        /// </summary>
        internal static Task RunOrdinaryRequestAsync(HttpContext context, Func<Task> next)
        {
            if (s_requestContext.Value is { PreserveFrameworkContext: true } request &&
                ReferenceEquals(context, request.Context) && s_frameworkAccessor.HttpContext == null)
            {
                return RunMirroredAsync(context, next);
            }
            return next();
        }

        private static async Task RunMirroredAsync(HttpContext context, Func<Task> next)
        {
            s_frameworkAccessor.HttpContext = context;
            try
            {
                await next().ConfigureAwait(false);
            }
            finally
            {
                if (ReferenceEquals(s_frameworkAccessor.HttpContext, context))
                {
                    s_frameworkAccessor.HttpContext = null;
                }
            }
        }

        /// <inheritdoc/>
        public IDisposable? Enter(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            // A framework accessor from outside the listener must not expose another request to callbacks.
            return s_frameworkAccessor.HttpContext == null ? new ValidationContext(context) : null;
        }

        /// <summary>
        /// Replaces the framework registration only when no external accessor can escape isolation.
        /// </summary>
        internal static void Configure(IServiceCollection services)
        {
            bool preserveFrameworkContext = services.Any(static descriptor =>
                !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IHttpContextAccessor));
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
                services[accessorIndex] = ServiceDescriptor.Singleton<IHttpContextAccessor>(
                    new WssHttpContextAccessor(preserveFrameworkContext));
            }
        }

        /// <summary>
        /// Lifetime of the isolated context in the current async flow.
        /// </summary>
        private sealed class ValidationContext : IDisposable
        {
            private readonly ContextHolder? m_previous = s_validationContext.Value;
            private readonly ContextHolder m_current;

            /// <summary>
            /// Activates the isolated request for callbacks in this async flow.
            /// </summary>
            public ValidationContext(HttpContext context)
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

        private sealed class ContextHolder(HttpContext context, bool preserve = false)
        {
            public HttpContext? Context { get; set; } = context;
            public bool PreserveFrameworkContext { get; } = preserve;
        }
    }
}
#endif
