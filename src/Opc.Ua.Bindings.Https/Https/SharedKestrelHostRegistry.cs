// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Identifies a single Kestrel host that can be shared across multiple
    /// <see cref="HttpsTransportListener"/> instances. The key is the
    /// <c>(host, port)</c> the listener wants to bind to. The first
    /// listener for a key configures the host's TLS certificate; later
    /// listeners must use a matching certificate (one TLS cert per
    /// <c>(host, port)</c> per TCP/TLS layering).
    /// </summary>
    /// <remarks>
    /// <para>
    /// TLS handshake happens before HTTP routing, so a single
    /// <c>HttpsConnectionAdapterOptions</c> applies to *all* requests on
    /// a given <c>(host, port)</c>; this implementation does not configure
    /// SNI selectors.
    /// </para>
    /// </remarks>
    internal readonly struct SharedHostKey : IEquatable<SharedHostKey>
    {
        public SharedHostKey(string host, int port)
        {
            Host = host ?? throw new ArgumentNullException(nameof(host));
            Port = port;
        }

        public string Host { get; }
        public int Port { get; }

        public bool Equals(SharedHostKey other)
        {
            return Port == other.Port &&
                string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase);
        }

        public override bool Equals(object? obj)
        {
            return obj is SharedHostKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Host), Port);
        }

        public override string ToString()
        {
            return $"{Host}:{Port}";
        }
    }

    /// <summary>
    /// DI-resolvable accessor that bridges <see cref="SharedHostStartup"/>
    /// to the late-bound <see cref="SharedKestrelHost"/>. Used because
    /// <c>Startup.Configure</c> runs synchronously during
    /// <c>IHost.StartAsync</c>, which is itself invoked from inside the
    /// <see cref="SharedKestrelHost"/> constructor — we cannot register
    /// <see cref="SharedKestrelHost"/> as a singleton up front because
    /// its instance does not exist yet at DI-registration time. The
    /// registry sets <see cref="Instance"/> immediately before starting
    /// the host so the request pipeline can resolve it on first request.
    /// </summary>
    internal sealed class SharedHostAccessor
    {
        public SharedKestrelHost? Instance { get; set; }
    }

    /// <summary>
    /// Process-wide registry of <see cref="SharedKestrelHost"/> instances
    /// keyed by <see cref="SharedHostKey"/>. The first
    /// <see cref="HttpsTransportListener"/> to <see cref="AcquireAsync(SharedHostKey, HttpsTransportListener, string, Func{SharedHostAccessor, IHost}, string, string, CancellationToken)"/> a key
    /// constructs the underlying Kestrel <see cref="IHost"/>; subsequent
    /// listeners that share the same key are registered as additional
    /// path-prefix handlers on the same host. On <see cref="SharedHostLease.DisposeAsync"/>
    /// the lease is decremented; when the last lease is released the
    /// host is stopped and removed from the registry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Listeners bound to <see cref="System.Net.IPEndPoint.MinPort"/> (i.e.
    /// random port 0) cannot meaningfully share a key with another listener
    /// because the OS picks the port dynamically; those listeners bypass
    /// the registry entirely.
    /// </para>
    /// </remarks>
#pragma warning disable CA1001 // process-wide singleton; SemaphoreSlim lives for the process lifetime and is released by the OS at exit
    internal sealed class SharedKestrelHostRegistry
#pragma warning restore CA1001
    {
        /// <summary>
        /// Process-wide singleton instance.
        /// </summary>
        public static SharedKestrelHostRegistry Instance { get; } = new();

        private SharedKestrelHostRegistry()
        {
        }

        /// <summary>
        /// Async-aware critical section because Acquire awaits AttachAndStartAsync
        /// and Release awaits StopAsync inside the registry-wide barrier.
        /// </summary>
        private readonly SemaphoreSlim m_lock = new(1, 1);
        private readonly Dictionary<SharedHostKey, SharedKestrelHost> m_hosts = [];

        /// <summary>
        /// Acquires (or creates) the shared host for <paramref name="key"/>
        /// and registers <paramref name="listener"/> with it. Returns a
        /// lease that must be disposed when the listener no longer needs
        /// the host (typically from <c>HttpsTransportListener.DisposeAsync</c>).
        /// </summary>
        /// <param name="key">The <c>(host, port)</c> the listener wants to bind to.</param>
        /// <param name="listener">The listener whose dispatcher should be wired in.</param>
        /// <param name="pathPrefix">
        /// The URL path prefix (typically the listener's
        /// <see cref="HttpsTransportListener.EndpointUrl"/> absolute path)
        /// the shared host's router will match requests against. Multiple
        /// listeners on the same key must register distinct prefixes;
        /// longest-prefix-wins.
        /// </param>
        /// <param name="hostFactory">
        /// Factory used to construct an unstarted <see cref="IHost"/>
        /// when no host exists for <paramref name="key"/> yet. The factory
        /// receives a <see cref="SharedHostAccessor"/> that the caller
        /// MUST register as a DI singleton in the IHost's service
        /// collection so <see cref="SharedHostStartup"/> can resolve it
        /// at request time. Invoked at most once per key.
        /// </param>
        /// <param name="serverCertificateThumbprint">
        /// SHA-1 thumbprint of the TLS certificate the listener will
        /// configure on the host. If a host already exists for
        /// <paramref name="key"/>, the existing thumbprint must match
        /// (single TLS cert per <c>(host, port)</c> per TCP/TLS layering);
        /// a mismatch throws <see cref="InvalidOperationException"/>.
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="hostFactory"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="InvalidOperationException"></exception>
        public ValueTask<SharedHostLease> AcquireAsync(
            SharedHostKey key,
            HttpsTransportListener listener,
            string pathPrefix,
            Func<SharedHostAccessor, IHost> hostFactory,
            string serverCertificateThumbprint,
            CancellationToken ct = default)
        {
            return AcquireAsync(
                key,
                listener,
                pathPrefix,
                hostFactory,
                serverCertificateThumbprint,
                string.Empty,
                ct);
        }

        /// <summary>
        /// Acquires a lease on the shared host for <paramref name="key"/> like
        /// <see cref="AcquireAsync(SharedHostKey, HttpsTransportListener, string, Func{SharedHostAccessor, IHost}, string, CancellationToken)"/>,
        /// and additionally requires the host-level settings of the listener
        /// (TLS client certificate mode, admission limits, middleware) to match
        /// those the host was built with. The host is built from one listener's
        /// settings and rebuilt from another's on certificate rotation, so
        /// listeners with different settings must not share it.
        /// </summary>
        /// <param name="key">The <c>(host, port)</c> of the shared host.</param>
        /// <param name="listener">The listener to register.</param>
        /// <param name="pathPrefix">The path the listener serves.</param>
        /// <param name="hostFactory">Builds the host when none exists yet.</param>
        /// <param name="serverCertificateThumbprint">Thumbprint of the TLS certificate.</param>
        /// <param name="hostSettings">
        /// A description of the listener's host-level settings; a mismatch
        /// with the existing host throws <see cref="InvalidOperationException"/>.
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="hostFactory"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="InvalidOperationException"></exception>
        public async ValueTask<SharedHostLease> AcquireAsync(
            SharedHostKey key,
            HttpsTransportListener listener,
            string pathPrefix,
            Func<SharedHostAccessor, IHost> hostFactory,
            string serverCertificateThumbprint,
            string hostSettings,
            CancellationToken ct = default)
        {
            if (hostFactory == null)
            {
                throw new ArgumentNullException(nameof(hostFactory));
            }
            if (string.IsNullOrEmpty(serverCertificateThumbprint))
            {
                throw new ArgumentException(
                    "TLS certificate thumbprint is required for shared host registration.",
                    nameof(serverCertificateThumbprint));
            }

            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!m_hosts.TryGetValue(key, out SharedKestrelHost? host))
                {
                    var accessor = new SharedHostAccessor();
                    host = new SharedKestrelHost(key, serverCertificateThumbprint, hostSettings);
                    accessor.Instance = host;
                    // Build + start the host with the accessor already wired
                    // into DI so the first request can resolve the SharedHost.
                    await StartHostAsync(host, accessor, hostFactory, ct).ConfigureAwait(false);
                    m_hosts[key] = host;
                }
                else if (!string.Equals(
                    host.ServerCertificateThumbprint,
                    serverCertificateThumbprint,
                    StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Cannot share Kestrel host on {key}: existing TLS cert " +
                        $"thumbprint {host.ServerCertificateThumbprint} does not " +
                        $"match new listener's thumbprint {serverCertificateThumbprint}.");
                }
                else if (!string.Equals(host.HostSettings, hostSettings, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Cannot share Kestrel host on {key}: the listener's host-level " +
                        $"settings ({hostSettings}) differ from the existing host's " +
                        $"({host.HostSettings}).");
                }

                host.AddListener(pathPrefix, listener);
                return new SharedHostLease(this, key, listener);
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Test helper: whether the shared host of the listener serves the TLS certificate with
        /// the given thumbprint. A rotation decides this in <see cref="RotateCertificateAsync"/>.
        /// </summary>
        internal async ValueTask<bool> IsServingCertificateAsync(
            SharedHostKey key,
            HttpsTransportListener listener,
            string serverCertificateThumbprint,
            CancellationToken ct = default)
        {
            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return m_hosts.TryGetValue(key, out SharedKestrelHost? host) &&
                    host.ContainsListener(listener) &&
                    string.Equals(
                        host.ServerCertificateThumbprint,
                        serverCertificateThumbprint,
                        StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Moves the shared host for <paramref name="key"/> to a new TLS
        /// certificate (Part 12 certificate rotation). The TLS certificate is
        /// a property of the whole <c>(host, port)</c>, so the host is rebuilt
        /// once by <paramref name="listener"/> with the new certificate and
        /// every listener registered on the old host is moved to the new one.
        /// Leases stay valid: they are keyed by <c>(key, listener)</c>.
        /// </summary>
        /// <remarks>
        /// The callbacks run while no other listener can rotate the host. A listener
        /// therefore never closes connections because of a certificate that another
        /// listener has replaced in the meantime.
        /// </remarks>
        /// <param name="key">The <c>(host, port)</c> of the shared host.</param>
        /// <param name="listener">The rotating listener.</param>
        /// <param name="getCurrentThumbprint">
        /// Returns the thumbprint of the certificate the host has to serve.
        /// </param>
        /// <param name="prepare">
        /// Called only when the host serves another certificate, before the host stops:
        /// closes the connections of the listener, prepares the new certificate and
        /// returns its thumbprint.
        /// </param>
        /// <param name="hostFactory">Builds the host with the new certificate.</param>
        /// <param name="rollbackFactory">
        /// Optional factory that builds the host with the certificate the host served
        /// until now. When the new host fails to start, a host is restarted
        /// with it for the same listeners before the error is rethrown.
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>
        /// <see cref="SharedHostRotation.NotShared"/> when <paramref name="listener"/> is
        /// not registered on a shared host for <paramref name="key"/>; the caller then
        /// restarts on its own.
        /// </returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="hostFactory"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal async ValueTask<SharedHostRotation> RotateCertificateAsync(
            SharedHostKey key,
            HttpsTransportListener listener,
            Func<string?> getCurrentThumbprint,
            Func<string> prepare,
            Func<SharedHostAccessor, IHost> hostFactory,
            Func<SharedHostAccessor, Certificate, IHost>? rollbackFactory = null,
            CancellationToken ct = default)
        {
            if (hostFactory == null)
            {
                throw new ArgumentNullException(nameof(hostFactory));
            }

            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!m_hosts.TryGetValue(key, out SharedKestrelHost? oldHost) ||
                    !oldHost.ContainsListener(listener))
                {
                    return SharedHostRotation.NotShared;
                }
                if (string.Equals(
                    oldHost.ServerCertificateThumbprint,
                    getCurrentThumbprint(),
                    StringComparison.OrdinalIgnoreCase))
                {
                    // Not changed, or another listener of this host rotated it already.
                    return SharedHostRotation.Unchanged;
                }

                string serverCertificateThumbprint = prepare();

                // The certificate a rollback restores. Taken from the host: after a
                // failed rotation the listener has pinned the one that did not start.
                using Certificate? servedCertificate = oldHost.ServerCertificate?.AddRef();

                // Stop the old host first: the new one binds the same port. A
                // TLS restart also forces every client to renegotiate (Part 12
                // 7.10.9), the same as the stop / start of a dedicated host.
                IReadOnlyList<KeyValuePair<string, HttpsTransportListener>> listeners =
                    oldHost.GetListeners();
                m_hosts.Remove(key);
                await oldHost.StopAsync(ct).ConfigureAwait(false);

                var accessor = new SharedHostAccessor();
                // Every listener on the host was admitted with the same
                // host-level settings, so rebuilding from the rotating
                // listener keeps them.
                var newHost = new SharedKestrelHost(key, serverCertificateThumbprint, oldHost.HostSettings);
                accessor.Instance = newHost;
                foreach (KeyValuePair<string, HttpsTransportListener> entry in listeners)
                {
                    newHost.AddListener(entry.Key, entry.Value);
                }
                try
                {
                    await StartHostAsync(newHost, accessor, hostFactory, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (rollbackFactory != null && servedCertificate != null)
                {
                    // Keep the listeners served: restart a host with the
                    // previous certificate, then surface the rotation error.
                    var restoredAccessor = new SharedHostAccessor();
                    var restoredHost = new SharedKestrelHost(
                        key,
                        oldHost.ServerCertificateThumbprint,
                        oldHost.HostSettings);
                    restoredAccessor.Instance = restoredHost;
                    foreach (KeyValuePair<string, HttpsTransportListener> entry in listeners)
                    {
                        restoredHost.AddListener(entry.Key, entry.Value);
                    }
                    try
                    {
                        await StartHostAsync(
                            restoredHost,
                            restoredAccessor,
                            restored => rollbackFactory(restored, servedCertificate),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception rollbackError)
                    {
                        throw new AggregateException(
                            $"Rotating the TLS certificate of the shared host on {key} failed and the " +
                            "host could not be restarted with the previous certificate.",
                            ex,
                            rollbackError);
                    }
                    m_hosts[key] = restoredHost;
                    throw;
                }
                m_hosts[key] = newHost;
                return SharedHostRotation.Rotated;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Builds and starts a shared host; a host that fails to start is
        /// stopped so it releases the port and the TLS certificate it owns.
        /// </summary>
        private static async ValueTask StartHostAsync(
            SharedKestrelHost host,
            SharedHostAccessor accessor,
            Func<SharedHostAccessor, IHost> hostFactory,
            CancellationToken ct)
        {
            try
            {
                // Build + start the host with the accessor already wired
                // into DI so the first request can resolve the SharedHost.
                IHost ihost = hostFactory(accessor);
                await host.AttachAndStartAsync(ihost, ct).ConfigureAwait(false);
            }
            catch
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Releases <paramref name="listener"/> from the host for
        /// <paramref name="key"/>. When the host's last listener is
        /// released the host is stopped and removed from the registry.
        /// </summary>
        internal async ValueTask ReleaseAsync(
            SharedHostKey key,
            HttpsTransportListener listener,
            CancellationToken ct = default)
        {
            SharedKestrelHost? toStop = null;
            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!m_hosts.TryGetValue(key, out SharedKestrelHost? host))
                {
                    return;
                }
                if (host.RemoveListener(listener))
                {
                    // Last listener gone — tear the host down.
                    m_hosts.Remove(key);
                    toStop = host;
                }
            }
            finally
            {
                m_lock.Release();
            }

            // Stop outside the registry lock to avoid blocking other
            // Acquire/Release calls during shutdown.
            if (toStop != null)
            {
                await toStop.StopAsync(ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Test helper: returns the number of distinct hosts the registry
        /// currently owns. Useful for asserting the ref-count lifecycle in
        /// <c>SharedKestrelHostTests</c>; not part of the production API.
        /// </summary>
        internal int Count
        {
            get
            {
                m_lock.Wait();
                try
                {
                    return m_hosts.Count;
                }
                finally
                {
                    m_lock.Release();
                }
            }
        }

        /// <summary>
        /// Test helper: returns the registered listener count for a key,
        /// or 0 if the key is not registered.
        /// </summary>
        internal int ListenerCount(SharedHostKey key)
        {
            m_lock.Wait();
            try
            {
                return m_hosts.TryGetValue(key, out SharedKestrelHost? host)
                    ? host.ListenerCount
                    : 0;
            }
            finally
            {
                m_lock.Release();
            }
        }
    }

    /// <summary>
    /// What a certificate rotation did with the shared host of a listener.
    /// </summary>
    internal enum SharedHostRotation
    {
        /// <summary>
        /// The listener is not registered on a shared host.
        /// </summary>
        NotShared,

        /// <summary>
        /// The host serves the current certificate already.
        /// </summary>
        Unchanged,

        /// <summary>
        /// The host was rebuilt with the current certificate.
        /// </summary>
        Rotated
    }

    /// <summary>
    /// One reference to a <see cref="SharedKestrelHost"/> held by a
    /// <see cref="HttpsTransportListener"/>. Disposing the lease unregisters
    /// the listener; when the last lease is disposed the underlying host
    /// is stopped.
    /// </summary>
    internal sealed class SharedHostLease : IAsyncDisposable
    {
        internal SharedHostLease(
            SharedKestrelHostRegistry registry,
            SharedHostKey key,
            HttpsTransportListener listener)
        {
            m_registry = registry;
            m_key = key;
            m_listener = listener;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) != 0)
            {
                return default;
            }
            return m_registry.ReleaseAsync(m_key, m_listener);
        }

        private readonly SharedKestrelHostRegistry m_registry;
        private readonly SharedHostKey m_key;
        private readonly HttpsTransportListener m_listener;
        private int m_disposed;
    }

    /// <summary>
    /// Wraps a Kestrel <see cref="IHost"/> shared by one or more
    /// <see cref="HttpsTransportListener"/> instances. The host's request
    /// pipeline routes by longest-prefix match on
    /// <see cref="HttpRequest.Path"/>; each registered listener handles
    /// every request whose path starts with the listener's
    /// <see cref="HttpsTransportListener.EndpointUrl"/> absolute path.
    /// </summary>
    internal sealed class SharedKestrelHost
    {
        internal SharedKestrelHost(
            SharedHostKey key,
            string serverCertificateThumbprint,
            string hostSettings = "")
        {
            Key = key;
            ServerCertificateThumbprint = serverCertificateThumbprint;
            HostSettings = hostSettings;
        }

        internal SharedHostKey Key { get; }
        internal string ServerCertificateThumbprint { get; }

        /// <summary>
        /// The host-level settings the host was built with; every listener
        /// sharing the host has the same.
        /// </summary>
        internal string HostSettings { get; }

        /// <summary>
        /// The physical HTTP connections of the host, which are counted in the
        /// host's admission scope rather than in one routed listener.
        /// </summary>
        internal HttpConnectionActivityRegistry HttpConnections { get; } = new();

        internal int ListenerCount
        {
            get
            {
                lock (m_lock)
                {
                    return m_listeners.Count;
                }
            }
        }

        /// <summary>
        /// Attaches the provided <paramref name="host"/> and starts it.
        /// Called by <see cref="SharedKestrelHostRegistry"/> after the
        /// <see cref="SharedHostAccessor"/> singleton has been wired so
        /// the request pipeline can resolve this instance on first
        /// request.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        internal async ValueTask AttachAndStartAsync(IHost host, CancellationToken ct = default)
        {
            if (m_host != null)
            {
                throw new InvalidOperationException("Shared host is already attached.");
            }
            m_host = host;
            await m_host.StartAsync(ct).ConfigureAwait(false);
        }

        internal void AddListener(string pathPrefix, HttpsTransportListener listener)
        {
            string path = NormalisePath(pathPrefix);
            lock (m_lock)
            {
                m_listeners[path] = listener;
                RebuildRouteOrder();
            }
        }

        /// <summary>
        /// Returns true if the removal cleared the last listener — the
        /// caller is then responsible for stopping the host (the registry
        /// does so outside its own lock).
        /// </summary>
        internal bool RemoveListener(HttpsTransportListener listener)
        {
            lock (m_lock)
            {
                string? matchedPath = null;
                foreach (KeyValuePair<string, HttpsTransportListener> entry in m_listeners)
                {
                    if (ReferenceEquals(entry.Value, listener))
                    {
                        matchedPath = entry.Key;
                        break;
                    }
                }
                if (matchedPath != null)
                {
                    m_listeners.Remove(matchedPath);
                    RebuildRouteOrder();
                }
                return m_listeners.Count == 0;
            }
        }

        internal HttpsTransportListener? RouteByPath(PathString requestPath)
        {
            string normalised = requestPath.HasValue ? requestPath.Value! : "/";
            lock (m_lock)
            {
                // Longest-prefix-wins; m_routeOrder is kept sorted longest-first
                // so the first matching entry is the most specific.
                foreach (string path in m_routeOrder)
                {
                    if (PrefixMatch(normalised, path))
                    {
                        return m_listeners[path];
                    }
                }
                // Fallback: when exactly one listener is registered on this
                // shared host, dispatch every request to it regardless of
                // path. This matches the historical single-listener behavior
                // (master's app.Run accepted every path), so out-of-path
                // requests such as the discovery suffix (/discovery) still
                // reach the listener instead of 404-ing.
                if (m_listeners.Count == 1)
                {
                    foreach (HttpsTransportListener only in m_listeners.Values)
                    {
                        return only;
                    }
                }
                return null;
            }
        }

        internal bool ContainsListener(HttpsTransportListener listener)
        {
            lock (m_lock)
            {
                foreach (HttpsTransportListener registered in m_listeners.Values)
                {
                    if (ReferenceEquals(registered, listener))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        internal IReadOnlyList<KeyValuePair<string, HttpsTransportListener>> GetListeners()
        {
            lock (m_lock)
            {
                return [.. m_listeners];
            }
        }

        /// <summary>
        /// Hands the TLS certificate the host serves to the host, so it lives
        /// as long as the host and not as long as the listener that built it.
        /// Disposed when the host stops.
        /// </summary>
        /// <param name="certificate">The certificate handed to Kestrel.</param>
        /// <param name="serverCertificate">
        /// The same certificate as <see cref="ServerCertificate"/>. The host keeps its own handle.
        /// </param>
        internal void OwnCertificate(IDisposable certificate, Certificate? serverCertificate = null)
        {
            Interlocked.Exchange(ref m_ownedCertificate, certificate)?.Dispose();
            Interlocked.Exchange(ref m_serverCertificate, serverCertificate?.AddRef())?.Dispose();
        }

        /// <summary>
        /// The TLS certificate the host serves, owned by the host until it stops.
        /// </summary>
        internal Certificate? ServerCertificate => m_serverCertificate;

        /// <summary>
        /// Returns the request pipeline of <paramref name="listener"/>,
        /// built by <paramref name="build"/> on its first request.
        /// </summary>
        /// <remarks>
        /// Building a branch runs the listener's startup contributors, which
        /// add endpoint data sources to the host's DI root (for example
        /// <c>UseEndpoints</c>). That collection is not thread-safe and is
        /// enumerated when the host is disposed, so a branch is built once,
        /// never concurrently with another, and never once the host stops.
        /// </remarks>
        /// <returns><c>null</c> when the host is stopping.</returns>
        internal RequestDelegate? GetOrBuildListenerPipeline(
            HttpsTransportListener listener,
            Func<HttpsTransportListener, RequestDelegate> build)
        {
            if (m_listenerPipelines.TryGetValue(listener, out RequestDelegate? pipeline))
            {
                return pipeline;
            }
            lock (m_pipelineLock)
            {
                if (m_pipelinesClosed)
                {
                    return null;
                }
                if (!m_listenerPipelines.TryGetValue(listener, out pipeline))
                {
                    pipeline = build(listener);
                    m_listenerPipelines[listener] = pipeline;
                }
                return pipeline;
            }
        }

        internal async ValueTask StopAsync(CancellationToken ct = default)
        {
            // Stop building listener pipelines before the host is disposed:
            // a build in progress completes first, and no request starts one
            // while the host disposes the endpoint data sources.
            lock (m_pipelineLock)
            {
                m_pipelinesClosed = true;
            }
            if (m_host != null)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(5));
                    await m_host.StopAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort shutdown.
                }
                m_host.Dispose();
                m_host = null;
            }
            Interlocked.Exchange(ref m_ownedCertificate, null)?.Dispose();
            Interlocked.Exchange(ref m_serverCertificate, null)?.Dispose();
        }

        private void RebuildRouteOrder()
        {
            // sort descending by path length so longest-prefix wins
            var sorted = new List<string>(m_listeners.Keys);
            sorted.Sort((a, b) => b.Length.CompareTo(a.Length));
            m_routeOrder = sorted;
        }

        private static bool PrefixMatch(string requestPath, string prefix)
        {
            if (prefix.Length > requestPath.Length)
            {
                return false;
            }
            if (!requestPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            // Avoid matching "/Abc" against prefix "/A" by requiring the
            // boundary to be end-of-path, '/' or '?'. A root prefix "/"
            // already matched the leading '/' above and accepts any sub-path.
            if (requestPath.Length == prefix.Length || prefix == "/")
            {
                return true;
            }
            char boundary = requestPath[prefix.Length];
            return boundary is '/' or '?';
        }

        private static string NormalisePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return "/";
            }
            // Drop trailing '/' (except for root) so "/A/" and "/A" match.
            if (path.Length > 1 && path[^1] == '/')
            {
                path = path[..^1];
            }
            return path;
        }

        private IHost? m_host;
        private IDisposable? m_ownedCertificate;
        private Certificate? m_serverCertificate;
        private readonly Lock m_lock = new();

        private readonly Dictionary<string, HttpsTransportListener> m_listeners =
            new(StringComparer.OrdinalIgnoreCase);

        private IReadOnlyList<string> m_routeOrder = [];

        private readonly Lock m_pipelineLock = new();
        private readonly ConcurrentDictionary<HttpsTransportListener, RequestDelegate> m_listenerPipelines = new();
        private bool m_pipelinesClosed;
    }
}
