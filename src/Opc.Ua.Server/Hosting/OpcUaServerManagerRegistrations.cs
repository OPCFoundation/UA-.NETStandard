// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// Retains a historian provider factory and its server-lifetime ownership setting.
    /// </summary>
    internal sealed class OpcUaServerHistorianRegistration
    {
        /// <summary>
        /// Creates a registration for an existing historian provider whose lifetime the server owns.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="provider"/> is <see langword="null"/>.
        /// </exception>
        public OpcUaServerHistorianRegistration(IHistorianProvider provider)
            : this(_ => provider, ownsProvider: true)
        {
            if (provider is null)
            {
                throw new ArgumentNullException(nameof(provider));
            }
        }

        /// <summary>
        /// Creates a registration with a provider factory and an explicit lifetime ownership setting.
        /// </summary>
        public OpcUaServerHistorianRegistration(
            Func<IServiceProvider, IHistorianProvider> factory,
            bool ownsProvider)
        {
            m_factory = factory ?? throw new ArgumentNullException(nameof(factory));
            OwnsProvider = ownsProvider;
        }

        /// <summary>
        /// Whether the server is responsible for disposing the resolved historian provider.
        /// </summary>
        public bool OwnsProvider { get; }

        /// <summary>
        /// Resolves the historian provider and rejects a null factory result.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="services"/> is <see langword="null"/>.
        /// </exception>
        public IHistorianProvider Resolve(IServiceProvider services)
        {
            if (services is null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            return m_factory(services) ??
                throw new InvalidOperationException(
                    "The historian provider factory returned null.");
        }

        private readonly Func<IServiceProvider, IHistorianProvider> m_factory;
    }

    /// <summary>
    /// Applies dependency-injected historian and pre-startup task registrations to a server.
    /// </summary>
    internal static class OpcUaServerRegistrationStaging
    {
        /// <summary>
        /// Stages registered historian providers and pre-startup tasks before server startup.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="server"/> compares equal to <see langword="null"/>;
        /// <paramref name="services"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static void Apply(
            StandardServer server,
            IServiceProvider services)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            foreach (OpcUaServerHistorianRegistration registration in
                services.GetServices<OpcUaServerHistorianRegistration>())
            {
                server.AddHistorianProvider(
                    registration.Resolve(services),
                    registration.OwnsProvider);
            }
            foreach (IServerPreStartupTask task in
                services.GetServices<IServerPreStartupTask>())
            {
                server.AddPreStartupTask(task);
            }
            // Application tasks may populate source registries used by address-space materialization.
            server.AddPreStartupTask(
                services.GetService<OpcUaServerAliasNameStartupTask>() ??
                new OpcUaServerAliasNameStartupTask(services));
        }
    }

    /// <summary>
    /// Retains the alias-name store registered for a server.
    /// </summary>
    internal sealed class OpcUaServerAliasNameStoreRegistration
    {
        /// <summary>
        /// Initializes the registration with the alias-name store.
        /// </summary>
        public OpcUaServerAliasNameStoreRegistration(IAliasNameStore store)
        {
            Store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// Alias-name store supplied by this registration.
        /// </summary>
        public IAliasNameStore Store { get; }
    }
}
