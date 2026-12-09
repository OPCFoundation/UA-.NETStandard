// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The services a <see cref="StandardServer"/> resolves its components from: the
    /// registrations of the server itself, then the host's service provider.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the single resolution path of the server. A server built without
    /// dependency injection uses it with its own registrations only; a hosted server
    /// adds the host's container with <see cref="StandardServer.UseServices"/>.
    /// </para>
    /// <para>
    /// Register before the server starts. A registration of the server wins over the
    /// host's: a server type that registers a component in its constructor keeps it
    /// when it is hosted.
    /// </para>
    /// </remarks>
    public sealed class ServerServices : IServiceProvider, IKeyedServiceProvider
    {
        /// <summary>
        /// Creates the services of a server.
        /// </summary>
        internal ServerServices()
        {
        }

        /// <summary>
        /// The host's service provider, or <c>null</c> when the server is not hosted.
        /// </summary>
        public IServiceProvider? Parent => Volatile.Read(ref m_parent);

        /// <summary>
        /// Registers a service instance of the server. The last registration of a type
        /// is the one <see cref="GetService"/> returns; every registration takes part in
        /// a component that combines all of them, such as the audit event sinks.
        /// </summary>
        /// <typeparam name="TService">The service type.</typeparam>
        /// <param name="instance">The instance. The caller keeps ownership.</param>
        /// <returns>These services.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="instance"/> is <c>null</c>.</exception>
        public ServerServices AddSingleton<TService>(TService instance)
            where TService : class
        {
            if (instance is null)
            {
                throw new ArgumentNullException(nameof(instance));
            }
            lock (m_lock)
            {
                if (!m_local.TryGetValue(typeof(TService), out List<object>? registrations))
                {
                    registrations = [];
                    m_local[typeof(TService)] = registrations;
                }
                registrations.Add(instance);
            }
            return this;
        }

        /// <summary>
        /// Registers a factory that creates a component of the server when it starts.
        /// The server owns what the factory creates.
        /// </summary>
        /// <typeparam name="TComponent">The component type.</typeparam>
        /// <param name="factory">Creates the component, or returns <c>null</c> to use the
        /// next resolution step (see <see cref="IServerComponentFactory{TComponent}"/>).</param>
        /// <returns>These services.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <c>null</c>.</exception>
        public ServerServices AddComponent<TComponent>(
            Func<IServerInternal, ApplicationConfiguration, TComponent?> factory)
            where TComponent : class
        {
            return AddSingleton<IServerComponentFactory<TComponent>>(
                new ServerComponentFactory<TComponent>(factory));
        }

        /// <inheritdoc/>
        public object? GetService(Type serviceType)
        {
            if (serviceType is null)
            {
                throw new ArgumentNullException(nameof(serviceType));
            }
            lock (m_lock)
            {
                if (m_local.TryGetValue(serviceType, out List<object>? registrations))
                {
                    return registrations[^1];
                }
            }
            return Parent?.GetService(serviceType);
        }

        /// <summary>
        /// Gets a keyed service from the host's service provider. The server's own
        /// registrations are not keyed.
        /// </summary>
        /// <param name="serviceType">The service type.</param>
        /// <param name="serviceKey">The service key.</param>
        /// <returns>The service, or <c>null</c> when the host has none or does not
        /// support keyed services.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="serviceType"/> is <c>null</c>.</exception>
        public object? GetKeyedService(Type serviceType, object? serviceKey)
        {
            if (serviceType is null)
            {
                throw new ArgumentNullException(nameof(serviceType));
            }
            return (Parent as IKeyedServiceProvider)?.GetKeyedService(serviceType, serviceKey);
        }

        /// <summary>
        /// Gets a keyed service from the host's service provider.
        /// </summary>
        /// <param name="serviceType">The service type.</param>
        /// <param name="serviceKey">The service key.</param>
        /// <returns>The service.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="serviceType"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The host has no such service.</exception>
        public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
        {
            if (serviceType is null)
            {
                throw new ArgumentNullException(nameof(serviceType));
            }
            if (Parent is IKeyedServiceProvider keyed)
            {
                return keyed.GetRequiredKeyedService(serviceType, serviceKey);
            }
            throw new InvalidOperationException(
                $"No keyed service for type '{serviceType}' with key '{serviceKey}' is registered.");
        }

        /// <summary>
        /// Gets the last registration of <typeparamref name="TService"/> from one level:
        /// the server's own registrations, or the host's service provider.
        /// </summary>
        /// <typeparam name="TService">The service type.</typeparam>
        /// <param name="host"><c>true</c> for the host's service provider,
        /// <c>false</c> for the server's own registrations.</param>
        /// <returns>The registration, or <c>null</c>.</returns>
        internal TService? GetLevelService<TService>(bool host)
            where TService : class
        {
            if (host)
            {
                return Parent?.GetService(typeof(TService)) as TService;
            }
            lock (m_lock)
            {
                return m_local.TryGetValue(typeof(TService), out List<object>? registrations)
                    ? (TService)registrations[^1]
                    : null;
            }
        }

        /// <summary>
        /// Gets every registration of <typeparamref name="TService"/>: the server's own,
        /// in registration order, then the host's.
        /// </summary>
        /// <typeparam name="TService">The service type.</typeparam>
        /// <returns>The registrations.</returns>
        internal List<TService> GetAll<TService>()
            where TService : class
        {
            var all = new List<TService>();
            lock (m_lock)
            {
                if (m_local.TryGetValue(typeof(TService), out List<object>? registrations))
                {
                    foreach (object registration in registrations)
                    {
                        all.Add((TService)registration);
                    }
                }
            }
            if (Parent is { } parent)
            {
                foreach (TService service in parent.GetServices<TService>())
                {
                    if (service is not null)
                    {
                        all.Add(service);
                    }
                }
            }
            return all;
        }

        /// <summary>
        /// Uses the host's service provider. Called once, by <see cref="StandardServer.UseServices"/>.
        /// </summary>
        internal void SetParent(IServiceProvider parent)
        {
            Volatile.Write(ref m_parent, parent);
        }

        private IServiceProvider? m_parent;
        private readonly Dictionary<Type, List<object>> m_local = [];
        private readonly Lock m_lock = new();
    }
}
