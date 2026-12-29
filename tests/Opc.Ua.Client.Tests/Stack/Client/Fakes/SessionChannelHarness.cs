// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.Stack.Client.Fakes
{
    /// <summary>
    /// Supplies real sessions and a real channel manager backed by scripted transport channels instead of a server.
    /// </summary>
    internal sealed class SessionChannelHarness : IAsyncDisposable
    {
        /// <summary>
        /// Creates the channel manager and client configuration with optional clock, recovery policy,
        /// and per-channel script configuration.
        /// </summary>
        /// <param name="telemetry">The telemetry context, or null to use the NUnit telemetry context.</param>
        /// <param name="timeProvider">The clock for sessions and channels, or null to use the system clock.</param>
        /// <param name="reconnectPolicy">
        /// The channel recovery policy, or null for one zero-delay attempt with no participant timeout.
        /// </param>
        /// <param name="configureChannel">
        /// The script configuration applied to each managed channel, but not to standalone channels.
        /// </param>
        public SessionChannelHarness(
            ITelemetryContext? telemetry = null,
            TimeProvider? timeProvider = null,
            IChannelReconnectPolicy? reconnectPolicy = null,
            Action<ScriptedChannel>? configureChannel = null)
        {
            Telemetry = telemetry ?? NUnitTelemetryContext.Create();
            TimeProvider = timeProvider ?? TimeProvider.System;
            m_configureChannel = configureChannel;
            Configuration = CreateConfiguration(Telemetry);
            var bindings = new Mock<ITransportChannelBindings>();
            bindings.Setup(b => b.Create(It.IsAny<string>(), It.IsAny<ITelemetryContext>()))
                .Returns(() => CreateManagedChannel());
            Manager = new ClientChannelManager(
                Configuration,
                Telemetry,
                bindings.Object,
                reconnectPolicy ??
                new ExponentialBackoffChannelReconnectPolicy
                    {
                        MinDelay = TimeSpan.Zero,
                        MaxDelay = TimeSpan.Zero,
                        MaxAttempts = 1,
                        ParticipantTimeout = Timeout.InfiniteTimeSpan
                    },
                TimeProvider);
        }

        /// <summary>
        /// Gets the client configuration shared by the real sessions and channel manager.
        /// </summary>
        public ApplicationConfiguration Configuration { get; }

        /// <summary>
        /// Gets the real channel manager whose transport bindings create scripted channels.
        /// </summary>
        public ClientChannelManager Manager { get; }

        /// <summary>
        /// Gets the telemetry context used by the client configuration and channel manager.
        /// </summary>
        public ITelemetryContext Telemetry { get; }

        /// <summary>
        /// Gets the clock supplied to the channel manager, sessions, and scripted response headers.
        /// </summary>
        public TimeProvider TimeProvider { get; }

        /// <summary>
        /// Gets the managed-channel scripts in creation order; standalone channels are not included.
        /// </summary>
        public List<ScriptedChannel> CreatedChannels { get; } = [];

        /// <summary>
        /// Gets whether the scripted transport accepts per-request delivery policies.
        /// </summary>
        public bool UseResponsePolicy { get; init; }

        /// <inheritdoc/>
        /// <remarks>
        /// Delegates asynchronous cleanup to the real channel manager.
        /// </remarks>
        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Creates and opens a real anonymous session through the channel manager with endpoint refresh
        /// and domain checks disabled.
        /// </summary>
        /// <param name="endpoint">The endpoint whose settings are used by the scripted transport.</param>
        public Task<Session> CreateSessionAsync(ConfiguredEndpoint endpoint)
        {
            return Session.CreateAsync(
                Manager,
                Configuration,
                endpoint,
                updateBeforeConnect: false,
                checkDomain: false,
                sessionName: "ClientChannelManagerManagedTests",
                sessionTimeout: 60000,
                identity: new UserIdentity(),
                timeProvider: TimeProvider,
                ct: default);
        }

        /// <summary>
        /// Creates a scripted channel with its endpoint already assigned, bypassing the manager,
        /// the per-channel configurator, and the open handler.
        /// </summary>
        /// <param name="endpoint">The endpoint settings assigned directly to the standalone channel.</param>
        public ScriptedChannel CreateOpenedStandaloneChannel(ConfiguredEndpoint endpoint)
        {
            var channel = new ScriptedChannel(Configuration.CreateMessageContext(), TimeProvider);
            channel.OpenForEndpoint(endpoint);
            return channel;
        }

        /// <summary>
        /// Creates an unsecured anonymous UA-TCP endpoint with a six-second operation timeout
        /// and automatic endpoint refresh disabled.
        /// </summary>
        /// <param name="endpointUrl">The URL used for both the endpoint and its server application URI.</param>
        public static ConfiguredEndpoint CreateEndpoint(string endpointUrl = "opc.tcp://localhost:4840")
        {
            var endpointConfiguration = new EndpointConfiguration
            {
                OperationTimeout = 6000
            };
            var description = new EndpointDescription
            {
                EndpointUrl = endpointUrl,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None,
                TransportProfileUri = Profiles.UaTcpTransport,
                UserIdentityTokens =
                [
                    new UserTokenPolicy
                    {
                        PolicyId = "anonymous",
                        TokenType = UserTokenType.Anonymous,
                        SecurityPolicyUri = SecurityPolicies.None
                    }
                ]
            };
            description.Server.ApplicationUri = endpointUrl;
            description.Server.ApplicationType = ApplicationType.Server;

            return new ConfiguredEndpoint(null, description, endpointConfiguration)
            {
                UpdateBeforeConnect = false
            };
        }

        private static ApplicationConfiguration CreateConfiguration(ITelemetryContext telemetry)
        {
            return new ApplicationConfiguration(telemetry)
            {
                ApplicationName = "ClientChannelManagerManagedTests",
                ApplicationType = ApplicationType.Client,
                ApplicationUri = "urn:localhost:ClientChannelManagerManagedTests",
                ProductUri = "urn:localhost:ClientChannelManagerManagedTests",
                ClientConfiguration = new ClientConfiguration
                {
                    DefaultSessionTimeout = 60000,
                    MinSubscriptionLifetime = 10000
                },
                TransportQuotas = new TransportQuotas
                {
                    OperationTimeout = 6000,
                    MaxMessageSize = 1_048_576,
                    MaxStringLength = 1_048_576,
                    MaxByteStringLength = 1_048_576,
                    MaxArrayLength = 65_535
                }
            };
        }

        private ITransportChannel CreateManagedChannel()
        {
            var channel = new ScriptedChannel(Configuration.CreateMessageContext(), TimeProvider);
            m_configureChannel?.Invoke(channel);
            CreatedChannels.Add(channel);
            return UseResponsePolicy ? channel.WithResponsePolicy() : channel.Channel;
        }

        private readonly Action<ScriptedChannel>? m_configureChannel;
    }
}
