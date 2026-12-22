// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Opc.Ua.Bindings;
using Opc.Ua.Schema;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.Hosting;

namespace Opc.Ua.Server
{
    public partial class StandardServer
    {
        /// <summary>
        /// The services the server resolves its components from: the registrations of
        /// the server itself, then the host's service provider (<see cref="UseServices"/>).
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is the one extension path for the subsystems of the server. Each
        /// component is resolved when the server starts, in this order (see
        /// <see cref="IServerComponentFactory{TComponent}"/>): a factory, an instance,
        /// the legacy property of the server where one exists, the built-in default.
        /// The server's own factory and instance are tried before the host's. The server
        /// owns and disposes what a factory creates; it never disposes a registered
        /// instance.
        /// </para>
        /// <list type="table">
        /// <listheader><term>Component</term><description>Built-in default</description></listheader>
        /// <item><term><see cref="ISessionManager"/></term><description><see cref="ISessionManagerFactory"/>, then <see cref="SessionManager"/></description></item>
        /// <item><term><see cref="ISubscriptionManager"/></term><description><see cref="SubscriptionManager"/></description></item>
        /// <item><term><see cref="IMonitoredItemQueueFactory"/></term><description><see cref="Server.MonitoredItemQueueFactory"/></description></item>
        /// <item><term><see cref="ISubscriptionStore"/></term><description>none</description></item>
        /// <item><term><see cref="IHistoryContinuationPointStore"/></term><description>the subscription store when it is one</description></item>
        /// <item><term><see cref="IRoleManager"/></term><description>the role manager of the server internals</description></item>
        /// <item><term><see cref="UserManagement.IUserManagement"/></term><description>none</description></item>
        /// <item><term><see cref="IServerAuthorizationPolicy"/></term><description><see cref="ServerAuthorizationPolicy.Default"/></description></item>
        /// <item><term><see cref="IAuditEventSink"/></term><description>every registration is added to the address-space sink</description></item>
        /// <item><term><see cref="IMainNodeManagerFactory"/></term><description><see cref="MainNodeManagerFactory"/>, with the push configuration services</description></item>
        /// <item><term><see cref="ResourceManager"/></term><description>default status code texts, then the registered resource configurations</description></item>
        /// </list>
        /// </remarks>
        public ServerServices Services => m_services;

        /// <summary>
        /// Uses the host's service provider for the components of the server. Call once,
        /// before the server starts. The hosting layer calls it for the server it creates.
        /// </summary>
        /// <remarks>
        /// Also stages the historian providers and pre-startup tasks registered in
        /// <paramref name="services"/>, and takes the security policy registry and the
        /// NodeId factory settings from it.
        /// </remarks>
        /// <param name="services">The host's service provider.</param>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">
        /// The server already uses another service provider, or it is running.
        /// </exception>
        public void UseServices(IServiceProvider services)
        {
            if (services is null)
            {
                throw new ArgumentNullException(nameof(services));
            }
            IServiceProvider? current = m_services.Parent;
            if (ReferenceEquals(current, services))
            {
                return;
            }
            if (current is not null)
            {
                throw new InvalidOperationException("The server already uses a service provider.");
            }
            if (m_serverInternal is not null)
            {
                throw new InvalidOperationException("The service provider must be set before the server starts.");
            }

            m_services.SetParent(services);
            if (services.GetService<ISecurityPolicyRegistry>() is { } securityPolicyRegistry)
            {
                SecurityPolicyRegistry = securityPolicyRegistry;
            }
            if (services.GetService<IRebasableNodeIdFactory>() is { } nodeIdFactory)
            {
                NodeIdFactory = nodeIdFactory;
            }
            if (services.GetService<NodeIdCollisionDetection>() is { } collisionDetection)
            {
                DetectNodeIdCollisions = collisionDetection.Enabled;
            }
            OpcUaServerRegistrationStaging.Apply(this, services);
        }

        /// <summary>
        /// The reverse connect component of the server.
        /// </summary>
        /// <remarks>
        /// Created on first use, or when the server starts with a
        /// <see cref="ServerConfiguration.ReverseConnect"/> section. A server that uses
        /// neither has no reverse connect component.
        /// </remarks>
        public IReverseConnectService ReverseConnect => GetOrCreateReverseConnect();

        /// <summary>
        /// Resolves the components of the server when it starts.
        /// </summary>
        internal ServerComponentResolver ComponentResolver => m_components;

        /// <summary>
        /// Applies the settings registered in <see cref="Services"/> to the server when it
        /// starts, before any startup callback runs. A registration wins over the value of
        /// the property; without one the property keeps its value.
        /// </summary>
        /// <remarks>
        /// Covers <see cref="IRedundantServerSetProvider"/>, <see cref="IGetEndpointsDirector"/>,
        /// <see cref="IRequestParkingPolicy"/>, <see cref="ITransportBindingRegistry"/>,
        /// <see cref="IServerRateLimiterProvider"/>, <see cref="ChunkReassemblyBudget"/>,
        /// <see cref="IServerSessionBindingProvider"/>, the resource isolation options,
        /// classifier and provider, and the complex type settings.
        /// </remarks>
        internal void ApplyServiceSettings()
        {
            if (m_services.GetService<IRedundantServerSetProvider>() is { } redundantServerSet)
            {
                RedundantServerSetProvider = redundantServerSet;
            }
            if (m_services.GetService<IGetEndpointsDirector>() is { } getEndpointsDirector)
            {
                GetEndpointsDirector = getEndpointsDirector;
            }
            if (m_services.GetService<IRequestParkingPolicy>() is { } parkingPolicy)
            {
                RequestParkingPolicy = parkingPolicy;
            }
            if (m_services.GetService<ITransportBindingRegistry>() is { } transportBindings &&
                !ReferenceEquals(TransportBindings, transportBindings))
            {
                TransportBindings = transportBindings;
            }
            if (m_services.GetService<IServerRateLimiterProvider>() is { } rateLimiterProvider)
            {
                RateLimiterProvider = rateLimiterProvider;
            }
            if (m_services.GetService<global::Opc.Ua.Bindings.ChunkReassemblyBudget>() is { } chunkReassemblyBudget)
            {
                ChunkReassemblyBudget = chunkReassemblyBudget;
            }
            if (m_services.GetService<IServerSessionBindingProvider>() is { } sessionBindingProvider)
            {
                SessionBindingProvider = sessionBindingProvider;
            }

            // Resource isolation: a registered options instance, or the options-pattern
            // value when something configures it.
            ServerResourceIsolationOptions? isolation = m_services.GetService<ServerResourceIsolationOptions>();
            if (isolation is null &&
                (m_services.GetAll<IConfigureOptions<ServerResourceIsolationOptions>>().Count > 0 ||
                 m_services.GetAll<IPostConfigureOptions<ServerResourceIsolationOptions>>().Count > 0))
            {
                isolation = m_services.GetService<IOptions<ServerResourceIsolationOptions>>()?.Value;
            }
            if (isolation is not null)
            {
                ResourceIsolationOptions = isolation;
            }
            if (m_services.GetService<IResourceIsolationClassifier>() is { } classifier)
            {
                ResourceIsolationClassifier = classifier;
            }
            if (m_services.GetService<IServerResourceIsolationProvider>() is { } isolationProvider)
            {
                ResourceIsolationProvider = isolationProvider;
            }

            // Complex types: loading is on by default; registered options can tune or
            // disable it.
            if (m_services.GetService<ServerComplexTypeOptions>() is { } complexTypeOptions)
            {
                ComplexTypeOptions = complexTypeOptions;
                LoadComplexTypes = complexTypeOptions.Enabled;
            }
            if (m_services.GetService<DataTypeDefinitionRegistry>() is { } complexTypeRegistry)
            {
                ComplexTypeRegistry = complexTypeRegistry;
            }
            if (m_services.GetService<ServerDataTypeDefinitionResolver>() is { } complexTypeResolver)
            {
                ComplexTypeResolverHolder = complexTypeResolver;
            }
        }

        /// <inheritdoc/>
        protected override ServerProperties LoadServerProperties()
        {
            ServerProperties? properties = m_services.GetService<ServerProperties>() ??
                m_services.GetService<IOptions<ServerProperties>>()?.Value;
            if (properties is null && m_services.Parent is null)
            {
                return base.LoadServerProperties();
            }

            // A hosted server, or one with registered properties, fills what is not set
            // from the application configuration and the assembly.
            ApplicationConfiguration configuration = Configuration ??
                throw new InvalidOperationException("The server configuration has not been assigned.");
            return new ServerProperties
            {
                ProductName = string.IsNullOrEmpty(properties?.ProductName)
                    ? configuration.ApplicationName ?? string.Empty : properties!.ProductName,
                ProductUri = string.IsNullOrEmpty(properties?.ProductUri)
                    ? configuration.ProductUri ?? string.Empty : properties!.ProductUri,
                ManufacturerName = properties?.ManufacturerName ?? string.Empty,
                SoftwareVersion = string.IsNullOrEmpty(properties?.SoftwareVersion)
                    ? Utils.GetAssemblySoftwareVersion() : properties!.SoftwareVersion,
                BuildNumber = string.IsNullOrEmpty(properties?.BuildNumber)
                    ? Utils.GetAssemblyBuildNumber() : properties!.BuildNumber,
                BuildDate = properties?.BuildDate ?? DateTime.MinValue
            };
        }

        /// <summary>
        /// Resolves the server's instance certificate for a security policy URI,
        /// for use by a custom session manager factory.
        /// </summary>
        private Certificate? GetInstanceCertificateForPolicy(string securityPolicyUri)
        {
            // Acquire a caller-owned handle for the policy's instance certificate
            // and return an independent ref-counted handle to the session manager,
            // which disposes it after the restored session takes its own reference
            // (the Session constructor AddRefs the server certificate).
            CertificateManager? certificates = CertificateManager;
            if (certificates == null)
            {
                return null;
            }
            EndpointDescription? endpoint = Endpoints.Find(
                candidate => candidate.SecurityPolicyUri == securityPolicyUri);
            using CertificateEntry? entry = endpoint == null
                ? certificates.AcquireApplicationCertificateBySecurityPolicy(securityPolicyUri)
                : AcquireEndpointCertificate(endpoint, certificates, SecurityPolicyRegistry);
            return entry?.Certificate?.AddRef();
        }

        private ReverseConnectService GetOrCreateReverseConnect()
        {
            ReverseConnectService? reverseConnect = Volatile.Read(ref m_reverseConnect);
            if (reverseConnect is not null)
            {
                return reverseConnect;
            }
            // Start, stop and disposal change the state under the same lock, so a
            // component created while the server is stopped is stopped, and one created
            // during or after disposal is disposed: neither starts a timer.
            lock (m_reverseConnectLock)
            {
                reverseConnect = m_reverseConnect;
                if (reverseConnect is not null)
                {
                    return reverseConnect;
                }
                // the component is complete before it is published; the lock release
                // orders the publication after its construction.
                m_reverseConnect = new ReverseConnectService(
                    () => IsAcceptingConnections,
                    CreateConnection,
                    TimeProvider,
                    m_logger);
                if (m_reverseConnectClosed)
                {
                    m_reverseConnect.Dispose();
                }
                else if (m_reverseConnectStopped)
                {
                    m_reverseConnect.Stop();
                }
                return m_reverseConnect;
            }
        }

        /// <summary>
        /// Starts reverse connect when the server is started: when the component exists
        /// or the configuration has a reverse connect section.
        /// </summary>
        private void StartReverseConnect(ApplicationConfiguration configuration)
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectStopped = false;
                ReverseConnectService? reverseConnect = configuration.ServerConfiguration?.ReverseConnect != null
                    ? GetOrCreateReverseConnect()
                    : m_reverseConnect;
                reverseConnect?.Start(configuration);
            }
        }

        /// <summary>
        /// Stops reverse connect when the server stops; a component created later
        /// starts stopped, until the server starts again.
        /// </summary>
        private void StopReverseConnect()
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectStopped = true;
                m_reverseConnect?.Stop();
            }
        }

        /// <summary>
        /// Disposes reverse connect when the server is disposed; a component created
        /// later is disposed too.
        /// </summary>
        private void CloseReverseConnect()
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectClosed = true;
                m_reverseConnect?.Dispose();
            }
        }

        /// <summary>
        /// Applies a reloaded configuration to reverse connect.
        /// </summary>
        private void ReloadReverseConnect(ApplicationConfiguration configuration)
        {
            ReverseConnectService? reverseConnect = configuration.ServerConfiguration?.ReverseConnect != null
                ? GetOrCreateReverseConnect()
                : Volatile.Read(ref m_reverseConnect);
            reverseConnect?.Reload(configuration);
        }

        /// <inheritdoc/>
        protected override void OnConnectionStatusChanged(object? sender, ConnectionStatusEventArgs e)
        {
            if (Volatile.Read(ref m_reverseConnect) is { } reverseConnect &&
                !reverseConnect.OnConnectionStatusChanged(e))
            {
                return;
            }
            base.OnConnectionStatusChanged(sender, e);
        }

        private readonly ServerComponentResolver m_components;
        private ReverseConnectService? m_reverseConnect;
        private readonly Lock m_reverseConnectLock = new();
        private bool m_reverseConnectStopped;
        private bool m_reverseConnectClosed;
        private readonly ServerServices m_services = new();
    }
}
