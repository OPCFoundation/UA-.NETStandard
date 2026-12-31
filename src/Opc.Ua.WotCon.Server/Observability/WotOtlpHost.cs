// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Bindings.Observability;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Server.Observability
{
    /// <summary>
    /// Opt-in lifetime owner of live OTLP routes for one WoT registry. A registry notification
    /// can close a route but cannot create one or redirect already queued observations.
    /// </summary>
    public sealed class WotOtlpHost : IHostedService, IAsyncDisposable
    {
        /// <summary>
        /// Creates a host for the named origin with a required local export policy and host allow-list.
        /// </summary>
        public WotOtlpHost(
            string registryId,
            IWotRegistryService registry,
            IWotOtlpPolicy policy,
            WotEndpointPolicy endpoints,
            TimeProvider? clock = null)
        {
            if (string.IsNullOrWhiteSpace(registryId))
            {
                throw new ArgumentException("An origin registry is required.", nameof(registryId));
            }
            m_registryId = registryId;
            m_registry = registry ?? throw new ArgumentNullException(nameof(registry));
            m_policy = policy ?? throw new ArgumentNullException(nameof(policy));
            m_endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
            m_clock = clock ?? TimeProvider.System;
        }

        /// <summary>
        /// Gets the per-route client factory. External callers always use the non-redirecting handler.
        /// </summary>
        internal Func<HttpClient> CreateClient { get; init; } = WotOtlpHttp.CreateClient;

        /// <inheritdoc/>
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (m_gate)
            {
                if (m_stopping is not null)
                {
                    throw new ObjectDisposedException(nameof(WotOtlpHost));
                }
                if (!m_started)
                {
                    m_registry.Changed += RegistryChanged;
                    m_started = true;
                }
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Activates one already selected route for the current committed publication.
        /// Callers retain the returned handle and submit only outputs selected for this route.
        /// </summary>
        public WotOtlpDelivery Activate(WotOtlpPublication publication, WotOtlpBinding binding)
        {
            if (publication is null)
            {
                throw new ArgumentNullException(nameof(publication));
            }
            if (binding is null)
            {
                throw new ArgumentNullException(nameof(binding));
            }
            if (publication.RegistryId != m_registryId ||
                !publication.IsCurrent(m_registry.Current) ||
                !Permits(binding, m_endpoints) ||
                m_policy.Authorize(publication, binding) is not IWotCredentialProvider credentials)
            {
                throw new UnauthorizedAccessException(
                    $"Receiver '{binding.Receiver.Name}' is not approved for this publication.");
            }
            lock (m_gate)
            {
                if (!m_started || m_stopping is not null || !publication.IsCurrent(m_registry.Current))
                {
                    throw new InvalidOperationException("The host or publication is not active.");
                }
                m_routes.RemoveAll(route => route.Stopped);
                foreach (WotOtlpDelivery route in m_routes)
                {
                    if (route.Publication.ResourceXid == publication.ResourceXid &&
                        (route.Publication.ViewRevision != publication.ViewRevision ||
                            !route.Publication.IsCurrent(m_registry.Current) ||
                            route.Binding.Name == binding.Name ||
                            Overlaps(route.Binding, binding)))
                    {
                        throw new InvalidOperationException("Retire the conflicting route before activation.");
                    }
                }
                var delivery = new WotOtlpDelivery(
                    publication, binding, m_registry, m_policy, m_endpoints, credentials, m_clock, CreateClient());
                m_routes.Add(delivery);
                return delivery;
            }
        }

        /// <inheritdoc/>
        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            lock (m_gate)
            {
                if (m_stopping is null)
                {
                    if (m_started)
                    {
                        m_registry.Changed -= RegistryChanged;
                    }
                    m_stopping = Task.WhenAll(m_routes.Select(route => route.Retire()));
                    m_routes.Clear();
                }
                return m_stopping.WaitAsync(cancellationToken);
            }
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            return new ValueTask(StopAsync());
        }

        /// <summary>
        /// Requires explicit host pinning as well as the regular WoT endpoint policy.
        /// </summary>
        internal static bool Permits(WotOtlpBinding binding, WotEndpointPolicy endpoints)
        {
            if (endpoints.AllowedHosts.Count == 0)
            {
                return false;
            }
            foreach (WotOtlpSignal signal in s_services)
            {
                if ((binding.Signals & signal) != 0 &&
                    ServiceResult.IsBad(WotEndpointValidator.Validate(
                        binding.GetEndpoint(signal).AbsoluteUri, endpoints, out _)))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool Overlaps(WotOtlpBinding first, WotOtlpBinding second)
        {
            foreach (WotOtlpSignal signal in s_services)
            {
                if ((first.Signals & second.Signals & signal) != 0 &&
                    first.GetEndpoint(signal).AbsoluteUri == second.GetEndpoint(signal).AbsoluteUri)
                {
                    return true;
                }
            }
            return false;
        }

        private void RegistryChanged(object? sender, WotRegistryChangedEventArgs args)
        {
            lock (m_gate)
            {
                WotRegistrySnapshot current = m_registry.Current;
                foreach (WotOtlpDelivery route in m_routes)
                {
                    if (!route.Publication.IsCurrent(current))
                    {
                        _ = route.Retire();
                    }
                }
                m_routes.RemoveAll(route => route.Stopped);
            }
        }

        private static readonly WotOtlpSignal[] s_services =
            [WotOtlpSignal.Metrics, WotOtlpSignal.Logs, WotOtlpSignal.Traces];

        private readonly Lock m_gate = new();
        private readonly string m_registryId;
        private readonly IWotRegistryService m_registry;
        private readonly IWotOtlpPolicy m_policy;
        private readonly WotEndpointPolicy m_endpoints;
        private readonly TimeProvider m_clock;
        private readonly List<WotOtlpDelivery> m_routes = [];
        private bool m_started;
        private Task? m_stopping;
    }
}
