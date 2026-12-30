// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Opc.Ua;
using Opc.Ua.Bindings;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Extension methods that install OPC UA transport bindings
    /// (listener + channel factories) into the host's
    /// <see cref="ITransportBindingRegistry"/>. Each binding package
    /// (HTTPS / WSS, Kestrel-TCP, Pcap, …) ships its own
    /// <c>Add*Transport()</c> extension on <see cref="IOpcUaBuilder"/>
    /// (or on this same class for the in-Core raw-socket TCP path).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The DI extensions install <see cref="ITransportBindingConfigurator"/>
    /// instances into the service collection. The
    /// <see cref="DefaultTransportBindingRegistry"/> singleton seeds the
    /// mandatory raw-socket <c>opc.tcp</c> factories and then runs
    /// every registered configurator at first resolution time, in
    /// registration order, so a downstream
    /// <c>AddKestrelOpcTcpTransport()</c> swaps the raw-socket listener
    /// for the Kestrel-hosted one (last-writer-wins per URI scheme).
    /// </para>
    /// <para>
    /// The mandatory <c>opc.tcp</c> transport is seeded by
    /// <see cref="OpcUaServiceCollectionExtensions.AddOpcUa(IServiceCollection)"/>
    /// (which calls <see cref="AddTransportBindingRegistry"/>), so an
    /// explicit <see cref="AddOpcTcpTransport(IOpcUaBuilder)"/> call is
    /// no longer required for the common case.
    /// </para>
    /// <para>
    /// Calling any <c>Add*Transport()</c> extension is idempotent — the
    /// <see cref="ITransportBindingRegistry"/> singleton is only added
    /// once via
    /// <see cref="ServiceCollectionDescriptorExtensions.TryAddSingleton{TService}(IServiceCollection, Func{IServiceProvider, TService})"/>.
    /// </para>
    /// </remarks>
    public static class OpcUaTransportBuilderExtensions
    {
        /// <summary>
        /// Registers the raw-socket <c>opc.tcp://</c> listener
        /// (<see cref="TcpTransportListenerFactory"/>) and channel
        /// (<see cref="TcpTransportChannelFactory"/>) factories on the
        /// host's <see cref="ITransportBindingRegistry"/>.
        /// </summary>
        /// <remarks>
        /// Composes with the other <c>Add*Transport()</c> overloads. To
        /// swap the raw-socket listener for the Kestrel-hosted one call
        /// <c>AddKestrelOpcTcpTransport()</c> AFTER
        /// <c>AddOpcTcpTransport()</c>.
        /// </remarks>
        /// <param name="builder">The OPC UA builder.</param>
        /// <returns>The same <paramref name="builder"/> instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IOpcUaBuilder AddOpcTcpTransport(this IOpcUaBuilder builder)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }

            builder.Services.AddTransportBindingRegistry();
            builder.Services.TryAddSingleton<BufferManagerFactoryOptions>();
            builder.Services.TryAddSingleton<IBufferManagerFactory, DefaultBufferManagerFactory>();
            builder.Services.AddSingleton<ITransportBindingConfigurator>(provider =>
            {
                IBufferManagerFactory bufferManagerFactory =
                    provider.GetRequiredService<IBufferManagerFactory>();
                return new TransportBindingConfigurator(registry =>
                {
                    if (!registry.HasListenerFactory(Utils.UriSchemeOpcTcp))
                    {
                        registry.RegisterListenerFactory(
                            new TcpTransportListenerFactory(bufferManagerFactory));
                    }
                    registry.RegisterChannelFactory(
                        new TcpTransportChannelFactory(bufferManagerFactory));
                });
            });
            return builder;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Registers the <c>opc.tls://</c> listener
        /// (<see cref="TlsTransportListenerFactory"/>) and channel
        /// (<see cref="TlsTransportChannelFactory"/>) factories of the OPC UA
        /// TLS tunnel on the host's <see cref="ITransportBindingRegistry"/>.
        /// </summary>
        /// <remarks>
        /// The tunnel carries the UA-CP messages of <c>opc.tcp</c> through a
        /// TLS 1.3 connection and closes a connection whose TLS handshake
        /// negotiated an algorithm the <see cref="TlsTunnelProfile"/> does not
        /// permit. A server offers it for every <c>opc.tls://</c> base address.
        /// </remarks>
        /// <param name="builder">The OPC UA builder.</param>
        /// <param name="profile">The profile the TLS connections have to comply
        /// with, or <c>null</c> for <see cref="TlsTunnelProfile.Default"/>.</param>
        /// <returns>The same <paramref name="builder"/> instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IOpcUaBuilder AddOpcTlsTransport(
            this IOpcUaBuilder builder,
            TlsTunnelProfile? profile = null)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }

            builder.Services.AddTransportBindingRegistry();
            builder.Services.TryAddSingleton<BufferManagerFactoryOptions>();
            builder.Services.TryAddSingleton<IBufferManagerFactory, DefaultBufferManagerFactory>();
            builder.Services.AddSingleton<ITransportBindingConfigurator>(provider =>
            {
                IBufferManagerFactory bufferManagerFactory =
                    provider.GetRequiredService<IBufferManagerFactory>();
                return new TransportBindingConfigurator(registry =>
                {
                    registry.RegisterListenerFactory(
                        new TlsTransportListenerFactory(
                            bufferManagerFactory,
                            profile ?? TlsTunnelProfile.Default));
                    registry.RegisterChannelFactory(
                        new TlsTransportChannelFactory(bufferManagerFactory, profile));
                });
            });
            return builder;
        }
#endif

        /// <summary>
        /// Installs a custom transport listener and channel factory pair
        /// for the URI scheme reported by
        /// <typeparamref name="TListenerFactory"/>.
        /// <typeparamref name="TListenerFactory"/> and
        /// <typeparamref name="TChannelFactory"/> must have a
        /// parameterless or constructor-injectable shape so they can be
        /// resolved out of the service provider.
        /// </summary>
        /// <typeparam name="TListenerFactory">The listener factory type.</typeparam>
        /// <typeparam name="TChannelFactory">The channel factory type.</typeparam>
        /// <param name="builder">The OPC UA builder.</param>
        /// <returns>The same <paramref name="builder"/> instance.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        public static IOpcUaBuilder AddCustomTransport<
            [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
                System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)]
        TListenerFactory,
            [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
                System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)]
        TChannelFactory>(
            this IOpcUaBuilder builder)
            where TListenerFactory : class, ITransportListenerFactory
            where TChannelFactory : class, ITransportChannelFactory
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }

            builder.Services.AddTransportBindingRegistry();
            builder.Services.TryAddSingleton<TListenerFactory>();
            builder.Services.TryAddSingleton<TChannelFactory>();
            builder.Services.AddSingleton<ITransportBindingConfigurator>(provider =>
            {
                TListenerFactory listenerFactory = provider.GetRequiredService<TListenerFactory>();
                TChannelFactory channelFactory = provider.GetRequiredService<TChannelFactory>();
                return new TransportBindingConfigurator(registry =>
                {
                    registry.RegisterListenerFactory(listenerFactory);
                    registry.RegisterChannelFactory(channelFactory);
                });
            });
            return builder;
        }

        /// <summary>
        /// Registers the <see cref="ITransportBindingRegistry"/>
        /// singleton if no consumer has done so already. The singleton
        /// factory seeds the mandatory raw-socket <c>opc.tcp</c> secure
        /// channel listener and tcp connection channel factories, then
        /// runs every registered
        /// <see cref="ITransportBindingConfigurator"/> in registration
        /// order at first resolution time so subsequent
        /// <c>Add*Transport()</c> calls compose cleanly.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <see cref="OpcUaServiceCollectionExtensions.AddOpcUa(IServiceCollection)"/>
        /// calls this method, so the mandatory <c>opc.tcp</c> transport is
        /// always available without any explicit
        /// <see cref="AddOpcTcpTransport(IOpcUaBuilder)"/> call.
        /// </para>
        /// <para>
        /// Because the seed runs before the registered configurators, any
        /// downstream <c>AddKestrelOpcTcpTransport()</c> /
        /// <c>AddHttpsTransport()</c> / <c>AddWssTransport()</c> /
        /// <c>AddCustomTransport&lt;,&gt;()</c> overrides the seeded defaults
        /// (last-writer-wins per URI scheme). A configurator may also call
        /// <see cref="ITransportBindingRegistry.RemoveListenerFactory"/> /
        /// <see cref="ITransportBindingRegistry.RemoveChannelFactory"/> to
        /// unregister the seeded defaults entirely.
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentNullException"></exception>
        public static IServiceCollection AddTransportBindingRegistry(this IServiceCollection services)
        {
            if (services is null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            services.TryAddSingleton<BufferManagerFactoryOptions>();
            services.TryAddSingleton<IBufferManagerFactory, DefaultBufferManagerFactory>();
            services.TryAddSingleton<ITransportBindingRegistry>(provider =>
            {
                var registry = new DefaultTransportBindingRegistry();

                // Seed the mandatory raw-socket opc.tcp secure channel listener
                // and tcp connection channel factories so opc.tcp is available
                // out of the box. This runs before the registered configurators
                // so any Add*Transport() override (Kestrel / HTTPS / WSS / custom)
                // or a RemoveListenerFactory/RemoveChannelFactory configurator can
                // still replace or drop these defaults.
                IBufferManagerFactory bufferManagerFactory =
                    provider.GetRequiredService<IBufferManagerFactory>();
                registry.RegisterListenerFactory(new TcpTransportListenerFactory(bufferManagerFactory));
                registry.RegisterChannelFactory(new TcpTransportChannelFactory(bufferManagerFactory));

                foreach (ITransportBindingConfigurator configurator in
                    provider.GetServices<ITransportBindingConfigurator>())
                {
                    configurator.Configure(registry);
                }
                return registry;
            });
            return services;
        }
    }
}
