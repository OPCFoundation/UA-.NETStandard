// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.PubSub.Application;
using Opc.Ua.PubSub.Configuration;
using Opc.Ua.PubSub.DataSets;
using Opc.Ua.PubSub.Diagnostics;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Encoding.Json;
using Opc.Ua.PubSub.Encoding.Uadp;
using Opc.Ua.PubSub.Groups;
using Opc.Ua.PubSub.MetaData;
using Opc.Ua.PubSub.Redundancy;
using Opc.Ua.PubSub.Scheduling;
using Opc.Ua.PubSub.Security;
using Opc.Ua.PubSub.StateMachine;
using Opc.Ua.PubSub.Transcoding;
using Opc.Ua.PubSub.Transports;
using PubSubJsonActionNetworkMessage = Opc.Ua.PubSub.Encoding.Json.JsonActionNetworkMessage;

namespace Opc.Ua.PubSub.Connections
{
    /// <summary>
    /// Default sealed <see cref="IPubSubConnection"/> implementation.
    /// Owns the transport binding, the encoder / decoder lookup, and
    /// the writer and reader groups attached to the connection.
    /// </summary>
    /// <remarks>
    /// Implements the PubSubConnection contract from
    /// <see href="https://reference.opcfoundation.org/specs/OPC-10000-14/v1.05.06/6.2.7">
    /// Part 14 §6.2.7 PubSubConnection</see>.
    /// </remarks>
    public sealed class PubSubConnection : IPubSubConnection, IAsyncDisposable
    {
        private readonly IPubSubTransportFactory m_transportFactory;
        private readonly IReadOnlyDictionary<string, INetworkMessageEncoder> m_encoders;
        private readonly IReadOnlyDictionary<string, INetworkMessageDecoder> m_decoders;
        private readonly ArrayOf<WriterGroup> m_writerGroups;
        private readonly ArrayOf<ReaderGroup> m_readerGroups;
        private readonly ITelemetryContext m_telemetry;
        private readonly TimeProvider m_timeProvider;
        private readonly IPubSubScheduler m_scheduler;
        private readonly IDataSetMetaDataRegistry m_metaDataRegistry;

        /// <summary>Metadata learned only from this connection, including its authentication provenance.</summary>
        private readonly DataSetMetaDataRegistry m_inboundMetaDataRegistry;

        private readonly IPubSubDiagnostics m_diagnostics;
        private readonly IPubSubActivationCoordinator m_activationCoordinator;
        private readonly IPubSubWriterCheckpointStore m_writerCheckpointStore;
        private readonly PubSubNonceSequenceSource? m_nonceSequences;
        private readonly UadpSecurityWrapper? m_securityWrapper;
        private readonly UadpSecurityWrapOptions m_securityWrapOptions;
        private readonly MessageSecurityMode m_requiredSecurityMode;
        private readonly int m_maxNetworkMessageSize;
        private readonly UadpReassembler m_reassembler;
        private readonly List<PubSubDiscoveryCollector> m_discoveryCollectors = [];
        private readonly Dictionary<ActionCorrelationKey, PendingActionRequest> m_pendingActions = [];
        private readonly Dictionary<ActionHandlerKey, ActionResponder> m_actionHandlers = [];
        private readonly HashSet<InboundMetaDataIdentity> m_inboundMetaDataIdentities = [];
        private readonly Dictionary<int, long> m_evictedMetaDataIdentities = [];
        private readonly Queue<(int Fingerprint, long Generation)> m_evictedMetaDataOrder = new();
        private long m_evictedMetaDataGeneration;
        private readonly HashSet<ushort> m_metaDataRecoveryWriterIds = [];
        private volatile bool m_metaDataRecoveryPending;
        private bool m_metaDataRecoveryRequested;
        private long m_lastMetaDataRecovery;
        private long m_actionResponsesNotSent;
        private int m_chunkSequenceNumber;
        private int m_discoverySequenceNumber;
        private int m_actionRequestId;
        private readonly ILogger<PubSubConnection> m_logger;
        private readonly Lock m_gate = new();
        private readonly Lock m_receivedSinksGate = new();
        private volatile IReceivedNetworkMessageSink[] m_receivedSinks = [];
        private IPubSubTransport? m_transport;
        private CancellationTokenSource? m_receiveCts;
        private Task? m_receiveLoop;
        private IAsyncDisposable? m_discoveryAnnouncementSchedule;
        private bool m_disposed;
        private readonly Dictionary<DiscoveryThrottleKey, long> m_discoveryResponseThrottle = [];
        private readonly Dictionary<DiscoveryThrottleKey, long> m_discoveryProbeDedup = [];

        /// <summary>
        /// Initializes a new <see cref="PubSubConnection"/>.
        /// </summary>
        /// <param name="configuration">Connection configuration.</param>
        /// <param name="transportFactory">Factory used to materialise the transport.</param>
        /// <param name="encoders">Encoders keyed by transport profile URI.</param>
        /// <param name="decoders">Decoders keyed by transport profile URI.</param>
        /// <param name="writerGroups">Writer groups owned by the connection.</param>
        /// <param name="readerGroups">Reader groups owned by the connection.</param>
        /// <param name="metaDataRegistry">Shared metadata registry.</param>
        /// <param name="diagnostics">Diagnostics sink.</param>
        /// <param name="telemetry">Telemetry context.</param>
        /// <param name="timeProvider">Clock.</param>
        /// <exception cref="PubSubConfigurationException">
        /// The configuration requires a security wrapper or distinct SecurityGroups.
        /// </exception>
        public PubSubConnection(
            PubSubConnectionDataType configuration,
            IPubSubTransportFactory transportFactory,
            IReadOnlyDictionary<string, INetworkMessageEncoder> encoders,
            IReadOnlyDictionary<string, INetworkMessageDecoder> decoders,
            ArrayOf<WriterGroup> writerGroups,
            ArrayOf<ReaderGroup> readerGroups,
            IDataSetMetaDataRegistry metaDataRegistry,
            IPubSubDiagnostics diagnostics,
            ITelemetryContext telemetry,
            TimeProvider timeProvider)
            : this(configuration, transportFactory, encoders, decoders,
                  writerGroups, readerGroups, metaDataRegistry, diagnostics,
                  telemetry, timeProvider,
                  securityWrapper: null,
                  securityWrapOptions: UadpSecurityWrapOptions.SignAndEncrypt,
                  maxNetworkMessageSize: 0,
                  requiredSecurityMode: MessageSecurityMode.None,
                  scheduler: null)
        {
        }

        /// <summary>
        /// Initializes a new <see cref="PubSubConnection"/> with an optional
        /// UADP security wrapper and the limits of the metadata registry for
        /// DataSetMetaData received without verified message security. See
        /// the overload that takes <see cref="UnauthenticatedMetaDataLimits"/>
        /// for the parameters.
        /// </summary>
        public PubSubConnection(
            PubSubConnectionDataType configuration,
            IPubSubTransportFactory transportFactory,
            IReadOnlyDictionary<string, INetworkMessageEncoder> encoders,
            IReadOnlyDictionary<string, INetworkMessageDecoder> decoders,
            ArrayOf<WriterGroup> writerGroups,
            ArrayOf<ReaderGroup> readerGroups,
            IDataSetMetaDataRegistry metaDataRegistry,
            IPubSubDiagnostics diagnostics,
            ITelemetryContext telemetry,
            TimeProvider timeProvider,
            UadpSecurityWrapper? securityWrapper,
            UadpSecurityWrapOptions securityWrapOptions,
            int maxNetworkMessageSize = 0,
            MessageSecurityMode requiredSecurityMode = MessageSecurityMode.None,
            IPubSubScheduler? scheduler = null,
            IPubSubActivationCoordinator? activationCoordinator = null,
            IPubSubWriterCheckpointStore? writerCheckpointStore = null)
            : this(configuration, transportFactory, encoders, decoders,
                  writerGroups, readerGroups, metaDataRegistry, diagnostics,
                  telemetry, timeProvider, securityWrapper, securityWrapOptions,
                  maxNetworkMessageSize, requiredSecurityMode, scheduler,
                  activationCoordinator, writerCheckpointStore,
                  unauthenticatedMetaDataLimits: null)
        {
        }

        /// <summary>
        /// Initializes a new <see cref="PubSubConnection"/> with an
        /// optional UADP security wrapper. When supplied the wrapper is
        /// invoked on every outbound UADP NetworkMessage and on every
        /// inbound UADP frame whose
        /// <c>ExtendedFlags1.SecurityEnabled</c> bit is set.
        /// </summary>
        /// <param name="configuration">Connection configuration.</param>
        /// <param name="transportFactory">Factory used to materialise the transport.</param>
        /// <param name="encoders">Encoders keyed by transport profile URI.</param>
        /// <param name="decoders">Decoders keyed by transport profile URI.</param>
        /// <param name="writerGroups">Writer groups owned by the connection.</param>
        /// <param name="readerGroups">Reader groups owned by the connection.</param>
        /// <param name="metaDataRegistry">Shared metadata registry.</param>
        /// <param name="diagnostics">Diagnostics sink.</param>
        /// <param name="telemetry">Telemetry context.</param>
        /// <param name="timeProvider">Clock.</param>
        /// <param name="securityWrapper">
        /// Optional UADP security wrapper resolved from the connection's
        /// SecurityKeyServices configuration.
        /// </param>
        /// <param name="securityWrapOptions">
        /// Sign/encrypt selection passed to
        /// <see cref="UadpSecurityWrapper.WrapAsync"/>.
        /// </param>
        /// <param name="maxNetworkMessageSize">
        /// Maximum size in bytes of a single outbound UADP NetworkMessage
        /// before chunking. <c>0</c> disables chunking.
        /// </param>
        /// <param name="requiredSecurityMode">
        /// Strictest <see cref="MessageSecurityMode"/> requested by any
        /// writer group, reader group or DataSetReader on this connection. When
        /// <see cref="MessageSecurityMode.Sign"/> or
        /// <see cref="MessageSecurityMode.SignAndEncrypt"/> the receive
        /// path rejects any inbound frame that is not secured to at
        /// least that level (fail-closed).
        /// </param>
        /// <param name="scheduler">
        /// Optional scheduler used for periodic discovery announcements.
        /// </param>
        /// <param name="activationCoordinator">Optional high-availability activation coordinator.</param>
        /// <param name="writerCheckpointStore">Optional writer SequenceNumber checkpoint store.</param>
        /// <param name="unauthenticatedMetaDataLimits">Limits for DataSetMetaData received without
        /// verified message security; <see langword="null"/> applies the limits of the registry. All
        /// parameters of this overload are required, so that it is never chosen for a call written
        /// against the other one.</param>
        /// <exception cref="PubSubConfigurationException">
        /// A required security wrapper is missing or the connection requests distinct SecurityGroups.
        /// </exception>
        public PubSubConnection(
            PubSubConnectionDataType configuration,
            IPubSubTransportFactory transportFactory,
            IReadOnlyDictionary<string, INetworkMessageEncoder> encoders,
            IReadOnlyDictionary<string, INetworkMessageDecoder> decoders,
            ArrayOf<WriterGroup> writerGroups,
            ArrayOf<ReaderGroup> readerGroups,
            IDataSetMetaDataRegistry metaDataRegistry,
            IPubSubDiagnostics diagnostics,
            ITelemetryContext telemetry,
            TimeProvider timeProvider,
            UadpSecurityWrapper? securityWrapper,
            UadpSecurityWrapOptions securityWrapOptions,
            int maxNetworkMessageSize,
            MessageSecurityMode requiredSecurityMode,
            IPubSubScheduler? scheduler,
            IPubSubActivationCoordinator? activationCoordinator,
            IPubSubWriterCheckpointStore? writerCheckpointStore,
            UnauthenticatedMetaDataLimits? unauthenticatedMetaDataLimits)
            : this(configuration, transportFactory, encoders, decoders, writerGroups, readerGroups,
                metaDataRegistry, diagnostics, telemetry, timeProvider, securityWrapper, securityWrapOptions,
                maxNetworkMessageSize, requiredSecurityMode, scheduler, activationCoordinator, writerCheckpointStore,
                unauthenticatedMetaDataLimits, null, null)
        {
        }

        /// <summary>
        /// Creates a connection that can consume durable nonce reservations when secured.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="configuration"/> is <see langword="null"/>;
        /// <paramref name="decoders"/> is <see langword="null"/>;
        /// <paramref name="diagnostics"/> is <see langword="null"/>;
        /// <paramref name="encoders"/> is <see langword="null"/>;
        /// <paramref name="metaDataRegistry"/> is <see langword="null"/>;
        /// <paramref name="telemetry"/> is <see langword="null"/>;
        /// <paramref name="timeProvider"/> is <see langword="null"/>;
        /// <paramref name="transportFactory"/> is <see langword="null"/>.
        /// </exception>
        internal PubSubConnection(
            PubSubConnectionDataType configuration,
            IPubSubTransportFactory transportFactory,
            IReadOnlyDictionary<string, INetworkMessageEncoder> encoders,
            IReadOnlyDictionary<string, INetworkMessageDecoder> decoders,
            ArrayOf<WriterGroup> writerGroups,
            ArrayOf<ReaderGroup> readerGroups,
            IDataSetMetaDataRegistry metaDataRegistry,
            IPubSubDiagnostics diagnostics,
            ITelemetryContext telemetry,
            TimeProvider timeProvider,
            UadpSecurityWrapper? securityWrapper,
            UadpSecurityWrapOptions securityWrapOptions,
            int maxNetworkMessageSize,
            MessageSecurityMode requiredSecurityMode,
            IPubSubScheduler? scheduler,
            IPubSubActivationCoordinator? activationCoordinator,
            IPubSubWriterCheckpointStore? writerCheckpointStore,
            UnauthenticatedMetaDataLimits? unauthenticatedMetaDataLimits,
            IPubSubNonceRangeStore? nonceRangeStore,
            IPubSubActivationFenceProvider? activationFenceProvider)
        {
            if (configuration is null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            if (transportFactory is null)
            {
                throw new ArgumentNullException(nameof(transportFactory));
            }
            if (encoders is null)
            {
                throw new ArgumentNullException(nameof(encoders));
            }
            if (decoders is null)
            {
                throw new ArgumentNullException(nameof(decoders));
            }
            if (metaDataRegistry is null)
            {
                throw new ArgumentNullException(nameof(metaDataRegistry));
            }
            if (diagnostics is null)
            {
                throw new ArgumentNullException(nameof(diagnostics));
            }
            if (telemetry is null)
            {
                throw new ArgumentNullException(nameof(telemetry));
            }
            if (timeProvider is null)
            {
                throw new ArgumentNullException(nameof(timeProvider));
            }
            bool configuredSecurity = PubSubSecurityWrapperResolver.TryResolveConnectionSecurity(
                configuration, out MessageSecurityMode configuredMode, out _);
            if (configuredSecurity && securityWrapper is null)
            {
                throw new PubSubConfigurationException(
                    [
                        new PubSubConfigurationIssue(
                            PubSubConfigurationIssueSeverity.Error,
                            "PSC1401",
                            $"Connection '{configuration.Name}' requires message security but no wrapper was supplied.",
                            $"Connections[{configuration.Name}]",
                            "8.3")
                    ]);
            }
            if (configuredMode == MessageSecurityMode.SignAndEncrypt ||
                (configuredMode == MessageSecurityMode.Sign &&
                    requiredSecurityMode != MessageSecurityMode.SignAndEncrypt))
            {
                requiredSecurityMode = configuredMode;
            }
            Configuration = configuration;
            m_transportFactory = transportFactory;
            m_encoders = encoders;
            m_decoders = decoders;
            m_writerGroups = writerGroups;
            WriterGroups = writerGroups.ToArrayOf<WriterGroup, IWriterGroup>(static group => group);
            m_readerGroups = readerGroups;
            ReaderGroups = readerGroups.ToArrayOf<ReaderGroup, IReaderGroup>(static group => group);
            m_metaDataRegistry = metaDataRegistry;
            m_inboundMetaDataRegistry = new DataSetMetaDataRegistry(
                metaDataRegistry, telemetry.CreateLogger<DataSetMetaDataRegistry>())
            {
                // Received metadata is kept per connection and the limits apply
                // to each of them. Limits passed to the connection hold for any
                // registry implementation; without them the ones configured on
                // the in-memory registry of the host apply.
                MaxUnauthenticatedCost = unauthenticatedMetaDataLimits?.MaxCost ??
                    (metaDataRegistry is DataSetMetaDataRegistry configured
                        ? configured.MaxUnauthenticatedCost
                        : DataSetMetaDataRegistry.DefaultMaxUnauthenticatedCost),
                UnauthenticatedIdleTimeout = unauthenticatedMetaDataLimits?.IdleTimeout ??
                    (metaDataRegistry is DataSetMetaDataRegistry configuredIdle
                        ? configuredIdle.UnauthenticatedIdleTimeout
                        : DataSetMetaDataRegistry.DefaultUnauthenticatedIdleTimeout),
                Clock = timeProvider,
                UnauthenticatedEvicted = OnInboundMetaDataEvicted,
                LookupMissed = OnInboundMetaDataLookupMissed
            };
            m_diagnostics = diagnostics;
            m_activationCoordinator = activationCoordinator ?? AlwaysActiveCoordinator.Instance;
            m_writerCheckpointStore = writerCheckpointStore ?? NullPubSubWriterCheckpointStore.Instance;
            if (securityWrapper is not null &&
                (nonceRangeStore is not null || m_activationCoordinator is not AlwaysActiveCoordinator))
            {
                m_nonceSequences = new PubSubNonceSequenceSource(
                    nonceRangeStore, m_activationCoordinator, activationFenceProvider);
            }
            m_telemetry = telemetry;
            m_timeProvider = timeProvider;
            m_scheduler = scheduler ?? new PubSubScheduler(telemetry, timeProvider);
            m_securityWrapper = securityWrapper;
            m_securityWrapOptions = requiredSecurityMode switch
            {
                MessageSecurityMode.SignAndEncrypt => UadpSecurityWrapOptions.SignAndEncrypt,
                MessageSecurityMode.Sign when securityWrapOptions != UadpSecurityWrapOptions.SignAndEncrypt =>
                    UadpSecurityWrapOptions.SignOnly,
                _ => securityWrapOptions
            };
            m_requiredSecurityMode = requiredSecurityMode;
            m_maxNetworkMessageSize = maxNetworkMessageSize;
            m_reassembler = new UadpReassembler(timeProvider);
            Name = configuration.Name ?? string.Empty;
            TransportProfileUri = configuration.TransportProfileUri ?? string.Empty;
            PublisherId = configuration.PublisherId.IsNull
                ? PublisherId.Null
                : PublisherId.From(configuration.PublisherId);
            m_logger = telemetry.CreateLogger<PubSubConnection>();
            State = new PubSubStateMachine(
                string.IsNullOrEmpty(Name) ? "connection" : Name,
                PubSubComponentKind.Connection,
                m_logger);
            foreach (WriterGroup wg in m_writerGroups)
            {
                State.AttachChild(wg.State);
                wg.ConfigureActivationCoordinator(
                    BuildWriterGroupComponentId(Name, wg.Name),
                    m_activationCoordinator,
                    activationFenceProvider);
                wg.ConfigureWriterCheckpointStore(m_writerCheckpointStore);
                wg.EncodingProfileOverride = ResolveEncoderProfile();
                wg.PubSubAddressing = new WriterGroup.PublisherIdHolder
                {
                    PublisherId = PublisherId
                };
                wg.PublishSink = (message, ct) =>
                    SendWriterGroupNetworkMessageAsync(wg, message, ct);
            }
            foreach (ReaderGroup rg in m_readerGroups)
            {
                State.AttachChild(rg.State);
                rg.ConfigureActivationCoordinator(
                    BuildReaderGroupComponentId(Name, rg.Name),
                    m_activationCoordinator);
            }
        }

        /// <inheritdoc/>
        public string Name { get; }

        /// <inheritdoc/>
        public PublisherId PublisherId { get; }

        /// <inheritdoc/>
        public string TransportProfileUri { get; }

        /// <inheritdoc/>
        public ArrayOf<IWriterGroup> WriterGroups { get; }

        /// <inheritdoc/>
        public ArrayOf<IReaderGroup> ReaderGroups { get; }

        /// <inheritdoc/>
        public PubSubConnectionDataType Configuration { get; }

        /// <inheritdoc/>
        public PubSubStateMachine State { get; }

        /// <summary>
        /// Connection-local received metadata over host-trusted configured descriptors.
        /// </summary>
        internal IDataSetMetaDataRegistry InboundMetaDataRegistry => m_inboundMetaDataRegistry;

        private bool RequiresInboundSecurity =>
            m_requiredSecurityMode is MessageSecurityMode.Sign
                or MessageSecurityMode.SignAndEncrypt;

        private const string MqttApplicationSegment = "application";
        private const string MqttConnectionSegment = "connection";
        private const string MqttEndpointsSegment = "endpoints";
        private const string MqttStatusSegment = "status";

        /// <summary>
        /// Currently bound transport, or <see langword="null"/> when
        /// the connection has not yet been enabled. Exposed only to
        /// the application-internal metadata publisher so it can
        /// emit retained-metadata frames per
        /// <see href="https://reference.opcfoundation.org/specs/OPC-10000-14/v1.05.06/7.3.4.8">
        /// Part 14 §7.3.4.8</see> /
        /// <see href="https://reference.opcfoundation.org/specs/OPC-10000-14/v1.05.06/7.2.4.6.4">
        /// §7.2.4.6.4</see> without re-implementing transport ownership.
        /// </summary>
        internal IPubSubTransport? CurrentTransport
        {
            get
            {
                lock (m_gate)
                {
                    return m_transport;
                }
            }
        }

        private async ValueTask ConfigureLastWillAsync(
            IPubSubTransport transport,
            CancellationToken cancellationToken)
        {
            if (transport is not IPubSubLastWillConfigurator willConfigurator ||
                transport is not IPubSubTopicProvider topicProvider)
            {
                return;
            }
            INetworkMessageEncoder? encoder = ResolveEncoder();
            if (encoder is null)
            {
                return;
            }
            string topic = topicProvider.BuildDiscoveryTopic(PublisherId, MqttStatusSegment);
            UadpDiscoveryResponseMessage willMessage = CreateStatusDiscoveryMessage(PubSubState.Error, isCyclic: false);
            PubSubNetworkMessage networkMessage = ConvertDiscoveryMessageForTransport(willMessage);
            ReadOnlyMemory<byte> payload = await EncodeNetworkMessageAsync(
                networkMessage, encoder, cancellationToken).ConfigureAwait(false);
            willConfigurator.ConfigureLastWill(topic, payload, retain: true);
        }

        private async ValueTask PublishStartupDiscoveryAnnouncementsAsync(CancellationToken cancellationToken)
        {
            if (CurrentTransport is not IPubSubTopicProvider
                and not IPubSubDiscoveryAnnouncementTransport)
            {
                return;
            }
            await SendDiscoveryResponseAsync(CreateApplicationInformationDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);
            await SendDiscoveryResponseAsync(CreatePublisherEndpointsDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);
            await SendDiscoveryResponseAsync(CreatePubSubConnectionDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);
            await SendDiscoveryResponseAsync(
                CreateStatusDiscoveryMessage(PubSubState.Operational, isCyclic: false),
                cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask StartPeriodicDiscoveryAnnouncementsAsync(CancellationToken cancellationToken)
        {
            IPubSubTransport? transport = CurrentTransport;
            if (transport is not IPubSubDiscoveryAnnouncementTransport announcementTransport ||
                announcementTransport.DiscoveryAnnounceRate == 0)
            {
                return;
            }
            var schedule = new PubSubSchedule(
                TimeSpan.FromMilliseconds(announcementTransport.DiscoveryAnnounceRate),
                TimeSpan.Zero,
                TimeSpan.Zero,
                TimeSpan.Zero);
            IAsyncDisposable registration = await m_scheduler.ScheduleAsync(
                schedule,
                PublishPeriodicDiscoveryAnnouncementsAsync,
                cancellationToken).ConfigureAwait(false);
            lock (m_gate)
            {
                m_discoveryAnnouncementSchedule = registration;
            }
        }

        private async ValueTask PublishPeriodicDiscoveryAnnouncementsAsync(CancellationToken cancellationToken)
        {
            await SendDiscoveryResponseAsync(CreateApplicationInformationDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);
            await SendDiscoveryResponseAsync(CreatePublisherEndpointsDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);
            await SendDiscoveryResponseAsync(CreatePubSubConnectionDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);

            // DataSetMetaData is part of the cyclic announcements. A publisher
            // whose transport only sends cannot be asked for it, so this is
            // how a subscriber that started later, or that evicted the
            // metadata while the publisher was idle, gets it again.
            await SendDataSetMetaDataDiscoveryResponsesAsync(s_allDataSetWriters, cancellationToken)
                .ConfigureAwait(false);
        }

        private static readonly UadpDiscoveryRequestMessage s_allDataSetWriters = new()
        {
            DiscoveryType = UadpDiscoveryType.DataSetMetaData
        };

        /// <inheritdoc/>
        public async ValueTask EnableAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!State.TryEnable())
            {
                return;
            }
            IPubSubTransport transport;
            try
            {
                transport = m_transportFactory.Create(
                    Configuration,
                    m_telemetry,
                    m_timeProvider);
            }
            catch (Exception ex)
            {
                m_logger.FailedToCreateTransport(ex, Name);
                _ = State.TryFault(StatusCodes.BadResourceUnavailable);
                throw;
            }

            try
            {
                await ConfigureLastWillAsync(transport, cancellationToken).ConfigureAwait(false);
                await transport.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transport.DisposeAsync().ConfigureAwait(false);
                _ = State.TryFault(StatusCodes.BadCommunicationError);
                throw;
            }

            lock (m_gate)
            {
                m_transport = transport;
            }

            if (State.TryMarkOperational())
            {
                _ = State.TryResumeCascade();
            }
            await PublishStartupDiscoveryAnnouncementsAsync(cancellationToken).ConfigureAwait(false);
            await StartPeriodicDiscoveryAnnouncementsAsync(cancellationToken).ConfigureAwait(false);

            // Start receive pump.
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (m_gate)
            {
                m_receiveCts = cts;
            }
            m_receiveLoop = Task.Run(() => ReceiveLoopAsync(cts.Token), cts.Token);

            for (int i = 0; i < m_readerGroups.Count; i++)
            {
                ReaderGroup rg = m_readerGroups[i];
                await rg.EnableAsync(cancellationToken).ConfigureAwait(false);
            }
            for (int i = 0; i < m_writerGroups.Count; i++)
            {
                WriterGroup wg = m_writerGroups[i];
                await wg.EnableAsync(cancellationToken).ConfigureAwait(false);
            }
            await ApplyActivationRolesAsync(cancellationToken).ConfigureAwait(false);
        }

        internal async ValueTask ApplyActivationRolesAsync(CancellationToken cancellationToken = default)
        {
            for (int i = 0; i < m_readerGroups.Count; i++)
            {
                ReaderGroup rg = m_readerGroups[i];
                await rg.ApplyActivationRoleAsync(cancellationToken).ConfigureAwait(false);
            }
            for (int i = 0; i < m_writerGroups.Count; i++)
            {
                WriterGroup wg = m_writerGroups[i];
                await wg.ApplyActivationRoleAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static string BuildWriterGroupComponentId(string connectionName, string groupName)
        {
            return $"pubsub:writergroup:{connectionName}:{groupName}";
        }

        private static string BuildReaderGroupComponentId(string connectionName, string groupName)
        {
            return $"pubsub:readergroup:{connectionName}:{groupName}";
        }

        /// <inheritdoc/>
        public async ValueTask DisableAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < m_writerGroups.Count; i++)
            {
                WriterGroup wg = m_writerGroups[i];
                await wg.DisableAsync(cancellationToken).ConfigureAwait(false);
            }
            for (int i = 0; i < m_readerGroups.Count; i++)
            {
                ReaderGroup rg = m_readerGroups[i];
                await rg.DisableAsync(cancellationToken).ConfigureAwait(false);
            }

            CancellationTokenSource? cts;
            Task? receiveLoop;
            IPubSubTransport? transport;
            IAsyncDisposable? discoveryAnnouncementSchedule;
            lock (m_gate)
            {
                cts = m_receiveCts;
                m_receiveCts = null;
                receiveLoop = m_receiveLoop;
                m_receiveLoop = null;
                discoveryAnnouncementSchedule = m_discoveryAnnouncementSchedule;
                m_discoveryAnnouncementSchedule = null;
                transport = m_transport;
                m_transport = null;
            }
            if (discoveryAnnouncementSchedule is not null)
            {
                await discoveryAnnouncementSchedule.DisposeAsync().ConfigureAwait(false);
            }
            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            if (receiveLoop is not null)
            {
                try
                {
                    await receiveLoop.ConfigureAwait(false);
                }
                catch
                {
                }
            }
            cts?.Dispose();
            if (transport is not null)
            {
                try
                {
                    await transport.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.TransportCloseFailed(ex);
                }
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            _ = State.TryDisable();
        }

        /// <summary>
        /// Sends a subscriber-side discovery request and collects
        /// responses received before <paramref name="timeout"/> elapses.
        /// </summary>
        /// <param name="request">Discovery request options.</param>
        /// <param name="timeout">Response collection timeout.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        /// <exception cref="InvalidOperationException"></exception>
        public async ValueTask<PubSubDiscoveryResult> RequestDiscoveryAsync(
            PubSubDiscoveryRequest request,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (timeout < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }
            cancellationToken.ThrowIfCancellationRequested();

            IPubSubTransport? transport;
            lock (m_gate)
            {
                transport = m_transport;
            }
            if (transport is null)
            {
                throw new InvalidOperationException(
                    "The PubSub connection must be enabled before discovery can be requested.");
            }

            var collector = new PubSubDiscoveryCollector(request);
            RegisterDiscoveryCollector(collector);
            using var probeCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task? probeTask = null;
            try
            {
                var message = new UadpDiscoveryRequestMessage
                {
                    PublisherId = PublisherId,
                    DiscoveryType = request.DiscoveryType,
                    DataSetWriterIds = request.DataSetWriterIds,
                    ProbeFilter = request.ProbeFilter
                };
                if (request.DiscoveryType == UadpDiscoveryType.Probe)
                {
                    probeTask = ProbeDiscoveryWithBackoffAsync(message, timeout, probeCts.Token);
                }
                else
                {
                    await SendNetworkMessageAsync(message, cancellationToken).ConfigureAwait(false);
                }
                return await collector.CollectAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    probeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                if (probeTask is not null)
                {
                    try
                    {
                        await probeTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
                UnregisterDiscoveryCollector(collector);
                collector.Dispose();
            }
        }

        private async Task ProbeDiscoveryWithBackoffAsync(
            UadpDiscoveryRequestMessage message,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var initialDelay = TimeSpan.FromMilliseconds(NextJitterMilliseconds(100, 501));
            await Task.Delay(initialDelay, cancellationToken).ConfigureAwait(false);
            var backoff = TimeSpan.FromMilliseconds(500);
            long start = m_timeProvider.GetTimestamp();
            while (!cancellationToken.IsCancellationRequested)
            {
                await SendNetworkMessageAsync(message, cancellationToken).ConfigureAwait(false);
                TimeSpan elapsed = m_timeProvider.GetElapsedTime(start);
                TimeSpan remaining = timeout - elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    return;
                }
                TimeSpan delay = backoff < remaining ? backoff : remaining;
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                if (backoff < TimeSpan.FromSeconds(8))
                {
                    backoff += backoff;
                }
            }
        }

        private static int NextJitterMilliseconds(int minInclusive, int maxExclusive)
        {
            // Down-level-safe replacement for RandomNumberGenerator.GetInt32, which is
            // unavailable on net48. Used only for non-deterministic
            // discovery probe jitter (Part 14 §7.2.4.6.12.2).
            uint range = (uint)(maxExclusive - minInclusive);
            byte[] buffer = new byte[4];
            uint limit = uint.MaxValue - (uint.MaxValue % range);
            uint value;
            using (var rng = RandomNumberGenerator.Create())
            {
                do
                {
                    rng.GetBytes(buffer);
                    value = BitConverter.ToUInt32(buffer, 0);
                }
                while (value >= limit);
            }
            return minInclusive + (int)(value % range);
        }

        /// <summary>
        /// Sends a requester-side Action request and waits for the correlated response.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        /// <exception cref="InvalidOperationException"></exception>
        public async ValueTask<PubSubActionResponse> InvokeActionAsync(
            PubSubActionRequest request,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (timeout < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }
            cancellationToken.ThrowIfCancellationRequested();

            IPubSubTransport? transport;
            lock (m_gate)
            {
                transport = m_transport;
            }
            if (transport is null)
            {
                throw new InvalidOperationException(
                    "The PubSub connection must be enabled before an Action can be invoked.");
            }

            ushort requestId = NewActionRequestId();
            ByteString correlationData = CreateCorrelationData(requestId);
            ushort actionTargetId = ResolveActionTargetId(request.Target);
            PubSubActionTarget target = request.Target with { ActionTargetId = actionTargetId };
            var pending = new PendingActionRequest(requestId, correlationData, target);
            RegisterPendingAction(pending);
            try
            {
                PubSubNetworkMessage message = CreateActionRequestMessage(
                    request,
                    target,
                    requestId,
                    correlationData);
                await SendNetworkMessageAsync(message, topic: null, cancellationToken)
                    .ConfigureAwait(false);
                return await pending.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                UnregisterPendingAction(pending.Key);
                pending.Dispose();
            }
        }

        /// <summary>
        /// Registers a responder-side Action handler for this connection.
        /// </summary>
        /// <param name="target">
        /// Action target handled by <paramref name="handler"/>.
        /// </param>
        /// <param name="handler">
        /// Action handler invoked for matching inbound Action requests.
        /// </param>
        /// <param name="allowUnsecured">
        /// When <c>false</c> (the default) inbound Action requests are served
        /// fail-closed: a request is only dispatched to a handler when it arrived
        /// over a verified message-secured (<c>Sign</c>/<c>SignAndEncrypt</c>)
        /// connection. Set to <c>true</c> only to deliberately accept Action
        /// requests on an unsecured connection (e.g. diagnostics), which exposes
        /// the handler to unauthenticated callers.
        /// </param>
        /// <param name="responseAddressPolicy">
        /// Validates the requestor-supplied response address before the response
        /// is published (SA-ACT-03). When <see langword="null"/> the safe default
        /// (<see cref="PubSubResponseAddressPolicy.Default"/>) is applied, which
        /// rejects arbitrary requestor topics on topic-based transports (MQTT/JSON)
        /// while still allowing datagram (UDP) round-trips that ignore the address.
        /// </param>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentException">
        /// The target is scoped to a different connection.
        /// </exception>
        public void RegisterActionHandler(
            PubSubActionTarget target,
            IPubSubActionHandler handler,
            bool allowUnsecured = false,
            PubSubResponseAddressPolicy? responseAddressPolicy = null)
        {
            if (target is null)
            {
                throw new ArgumentNullException(nameof(target));
            }
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            if (!string.IsNullOrEmpty(target.ConnectionName) &&
                !string.Equals(Name, target.ConnectionName, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "The Action target is scoped to a different connection.", nameof(target));
            }
            var responder = new ActionResponder(
                handler,
                allowUnsecured,
                responseAddressPolicy ?? PubSubResponseAddressPolicy.Default);
            ushort actionTargetId = ResolveActionTargetId(target);
            var key = new ActionHandlerKey(target.DataSetWriterId, actionTargetId, target.ActionName);
            lock (m_gate)
            {
                m_actionHandlers[key] = responder;
                m_actionHandlers[new ActionHandlerKey(
                    target.DataSetWriterId,
                    actionTargetId,
                    string.Empty)] = responder;
            }
        }

        /// <inheritdoc/>
        public IDisposable RegisterReceivedNetworkMessageSink(IReceivedNetworkMessageSink sink)
        {
            if (sink is null)
            {
                throw new ArgumentNullException(nameof(sink));
            }
            lock (m_receivedSinksGate)
            {
                IReceivedNetworkMessageSink[] current = m_receivedSinks;
                var updated = new IReceivedNetworkMessageSink[current.Length + 1];
                Array.Copy(current, updated, current.Length);
                updated[current.Length] = sink;
                m_receivedSinks = updated;
            }
            return new ReceivedSinkRegistration(this, sink);
        }

        private void RemoveReceivedSink(IReceivedNetworkMessageSink sink)
        {
            lock (m_receivedSinksGate)
            {
                IReceivedNetworkMessageSink[] current = m_receivedSinks;
                int index = Array.IndexOf(current, sink);
                if (index < 0)
                {
                    return;
                }
                var updated = new IReceivedNetworkMessageSink[current.Length - 1];
                Array.Copy(current, 0, updated, 0, index);
                Array.Copy(current, index + 1, updated, index, current.Length - index - 1);
                m_receivedSinks = updated;
            }
        }

        private async ValueTask NotifyReceivedSinksAsync(
            PubSubNetworkMessage message,
            ReadOnlyMemory<byte> frame,
            bool frameSecured,
            CancellationToken cancellationToken)
        {
            IReceivedNetworkMessageSink[] sinks = m_receivedSinks;
            if (sinks.Length == 0)
            {
                return;
            }
            var received = new ReceivedNetworkMessage
            {
                Message = message,
                Frame = frame,
                FrameSecured = frameSecured,
                SourceTransportProfileUri = TransportProfileUri,
                SourceConnectionName = Name
            };
            for (int i = 0; i < sinks.Length; i++)
            {
                try
                {
                    await sinks[i].OnReceivedAsync(received, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    m_logger.ReceivedMessageSinkThrew(ex, Name);
                }
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
        {
            IPubSubTransport? transport;
            lock (m_gate)
            {
                transport = m_transport;
            }
            if (transport is null)
            {
                return;
            }
            INetworkMessageDecoder? decoder = ResolveDecoder();
            if (decoder is null)
            {
                m_logger.NoDecoderRegistered(TransportProfileUri);
                return;
            }
            var context = new PubSubNetworkMessageContext(
                ServiceMessageContext.CreateEmpty(m_telemetry),
                m_inboundMetaDataRegistry,
                m_diagnostics,
                m_timeProvider);
            try
            {
                await foreach (PubSubTransportFrame frame
                    in transport.ReceiveAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Nothing that happens while one frame is processed may end
                    // the loop: it is started once per connection and is never
                    // restarted, so an exception here would silently stop all
                    // reception on the connection.
                    try
                    {
                        ReadOnlyMemory<byte> framePayload = frame.Payload;
                        ReadOnlyMemory<byte> rawFrame = frame.Payload;
                        bool frameSecured = false;
                        bool frameVerified = false;
                        bool singleFrame = true;

                        if (UadpDecoder.TryReadPrefix(framePayload, out UadpPrefixInfo framePrefix))
                        {
                            int prefixLength = framePrefix.PrefixLength;
                            bool securityEnabled = framePrefix.SecurityEnabled;
                            PublisherId framePublisherId = framePrefix.PublisherId;
                            ushort frameWriterGroupId = framePrefix.WriterGroupId;

                            // Unified inbound message-security enforcement applied to
                            // single NetworkMessages and to every chunk NetworkMessage:
                            // each chunk is secured on its own (Part 14 §7.2.4.4.4), so
                            // chunks are verified, decrypted and replay-checked before
                            // they reach the reassembler.
                            if (RequiresInboundSecurity)
                            {
                                // Fail-closed: a secured reader never accepts
                                // an unsecured frame and never trusts the
                                // wire's securityEnabled bit to opt out.
                                if (m_securityWrapper is null || !securityEnabled)
                                {
                                    RecordSecurityFailure(
                                        StatusCodes.BadSecurityModeRejected,
                                        "Inbound frame is not secured to the reader's " +
                                        "configured SecurityMode.");
                                    m_logger.DroppingUnsecuredInboundFrame(Name, m_requiredSecurityMode);
                                    continue;
                                }
                                (ReadOnlyMemory<byte> Payload, bool SignatureVerified)? unwrapped =
                                    await TryUnwrapInboundAsync(
                                        framePayload, prefixLength,
                                        framePublisherId, frameWriterGroupId,
                                        m_requiredSecurityMode, cancellationToken)
                                        .ConfigureAwait(false);
                                if (unwrapped is null)
                                {
                                    continue;
                                }
                                framePayload = unwrapped.Value.Payload;
                                frameVerified = unwrapped.Value.SignatureVerified;
                            }
                            else if (m_securityWrapper is not null && securityEnabled)
                            {
                                (ReadOnlyMemory<byte> Payload, bool SignatureVerified)? unwrapped =
                                    await TryUnwrapInboundAsync(
                                        framePayload, prefixLength,
                                        framePublisherId, frameWriterGroupId,
                                        MessageSecurityMode.None, cancellationToken)
                                        .ConfigureAwait(false);
                                if (unwrapped is null)
                                {
                                    continue;
                                }
                                framePayload = unwrapped.Value.Payload;

                                // No SecurityMode is required here, so a frame
                                // without a signature unwraps too. A message put
                                // together from chunks is not treated as verified
                                // either: unsigned chunks can be mixed into it.
                                frameVerified = unwrapped.Value.SignatureVerified && !framePrefix.ChunkMessage;
                            }

                            if (framePrefix.ChunkMessage)
                            {
                                ReadOnlyMemory<byte>? reassembled;
                                try
                                {
                                    reassembled = TryReassembleChunk(framePayload, framePrefix);
                                }
                                catch (Exception ex)
                                {
                                    // Fail-soft: a malformed or hostile chunk
                                    // must not terminate the receive loop.
                                    m_diagnostics.Increment(
                                        PubSubDiagnosticsCounterKind.ChunksDiscarded);
                                    m_logger.InboundUadpChunkReassemblyThrew(ex);
                                    continue;
                                }
                                if (reassembled is null)
                                {
                                    continue;
                                }
                                framePayload = reassembled.Value;
                                // The message was reassembled from multiple chunk
                                // frames, so no single wire frame faithfully
                                // represents it; disable the raw-frame fast path.
                                singleFrame = false;
                            }

                            frameSecured = securityEnabled;
                        }
                        else if (RequiresInboundSecurity)
                        {
                            // Fail-closed: the frame is not a UADP NetworkMessage
                            // (e.g. a JSON frame, for which no message-security
                            // wrapper exists), so it cannot be authenticated or
                            // decrypted to satisfy the reader's configured
                            // SecurityMode. Dropping it here prevents an attacker
                            // from delivering forged, unsecured non-UADP frames to
                            // application sinks on a secured reader. Mirrors the
                            // send-side refusal to publish unsecured non-UADP
                            // messages on a connection configured for security.
                            RecordSecurityFailure(
                                StatusCodes.BadSecurityModeRejected,
                                "Inbound non-UADP frame cannot satisfy the reader's " +
                                "configured SecurityMode.");
                            // Logged at Debug: this is a per-frame hot path and a
                            // flood of non-UADP frames (hostile or misconfigured)
                            // must not amplify into high-volume warning logs. The
                            // security-failure counter incremented above is the
                            // rate-safe operational signal.
                            m_logger.DroppingNonUadpInboundFrame(Name, m_requiredSecurityMode);
                            continue;
                        }

                        // Only a frame whose signature was verified above is
                        // authenticated. The security flag of the frame and a known
                        // SecurityTokenId are not enough: both are sender-controlled.
                        bool frameAuthenticated = frameVerified;
                        PubSubNetworkMessage? message;
                        try
                        {
                            message = await decoder.TryDecodeAsync(framePayload, context, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            m_logger.DecoderThrewOnInboundFrame(ex);
                            continue;
                        }
                        if (m_metaDataRecoveryPending)
                        {
                            await TryRecoverEvictedMetaDataAsync(cancellationToken).ConfigureAwait(false);
                        }
                        if (message is null)
                        {
                            continue;
                        }
                        if (message is UadpDiscoveryRequestMessage discoveryRequest)
                        {
                            await TryRespondToDiscoveryRequestAsync(discoveryRequest, cancellationToken)
                                .ConfigureAwait(false);
                            continue;
                        }
                        if (message is UadpDiscoveryResponseMessage discoveryResponse)
                        {
                            RouteInboundDiscoveryResponse(discoveryResponse);
                            _ = TryRouteInboundMetaData(message, frameAuthenticated, framePayload.Length);
                            continue;
                        }
                        if (message is UadpActionRequestMessage actionRequest)
                        {
                            await TryRespondToActionRequestAsync(actionRequest, cancellationToken)
                                .ConfigureAwait(false);
                            continue;
                        }
                        if (message is UadpActionResponseMessage actionResponse)
                        {
                            RouteInboundActionResponse(actionResponse);
                            continue;
                        }
                        if (message is PubSubJsonActionNetworkMessage jsonAction &&
                            await TryRouteJsonActionAsync(jsonAction, cancellationToken).ConfigureAwait(false))
                        {
                            continue;
                        }
                        if (TryRouteInboundMetaData(message, frameAuthenticated, framePayload.Length))
                        {
                            continue;
                        }
                        await NotifyReceivedSinksAsync(
                            message, singleFrame ? rawFrame : default, frameSecured, cancellationToken)
                            .ConfigureAwait(false);
                        for (int i = 0; i < m_readerGroups.Count; i++)
                        {
                            ReaderGroup rg = m_readerGroups[i];
                            try
                            {
                                await rg.DispatchAsync(message, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                m_logger.ReaderGroupDispatchThrew(ex, rg.Name);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Includes an OperationCanceledException that does not
                        // come from the loop's own token, e.g. from a handler,
                        // sink or transport that cancelled its own operation.
                        m_logger.InboundFrameProcessingThrew(ex, Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                m_logger.ReceiveLoopTerminated(ex);
            }
        }

        /// <summary>
        /// Routes an inbound MetaData NetworkMessage
        /// (<c>JsonMetaDataMessage</c> or
        /// <c>UadpDiscoveryResponseMessage</c> with
        /// <c>DiscoveryType = DataSetMetaData</c>) into the connection
        /// scoped <see cref="IDataSetMetaDataRegistry"/>, ensuring the
        /// <c>MetaDataChanged</c> event fires per
        /// <see href="https://reference.opcfoundation.org/Core/Part14/v105/docs/6.2.9.4">
        /// Part 14 §6.2.9.4</see> and
        /// <see href="https://reference.opcfoundation.org/Core/Part14/v105/docs/7.3.4.8">
        /// §7.3.4.8</see>.
        /// </summary>
        /// <param name="message">Decoded inbound NetworkMessage.</param>
        /// <param name="authenticated"><see langword="true"/> when the
        /// frame carried verified message security.</param>
        /// <param name="frameLength">Length in bytes of the frame that
        /// carried the metadata; charged to the budget for unauthenticated
        /// metadata of the registry.</param>
        /// <returns><see langword="true"/> when the message was a
        /// metadata frame (so callers should skip the data-side
        /// dispatch).</returns>
        /// <remarks>
        /// Metadata frames are not trusted blindly. Only identities that
        /// a configured DataSetReader of this connection would accept
        /// are registered (a reader with a wildcard PublisherId or
        /// DataSetWriterId accepts any value for that part), and at most
        /// <see cref="MaxInboundMetaDataIdentities"/> distinct identities
        /// are registered per connection, so a flood of fabricated
        /// identities cannot grow the registry without bound.
        /// </remarks>
        internal bool TryRouteInboundMetaData(
            PubSubNetworkMessage message,
            bool authenticated = false,
            int frameLength = 0)
        {
            return TryRouteInboundMetaData(
                m_inboundMetaDataRegistry,
                message,
                m_logger,
                authenticated,
                AdmitInboundMetaDataIdentity,
                frameLength,
                ReleaseInboundMetaDataIdentity,
                CommitInboundMetaDataIdentity);
        }

        /// <summary>
        /// Maximum number of distinct (PublisherId, WriterGroupId,
        /// DataSetWriterId) identities one connection registers from
        /// inbound metadata frames.
        /// </summary>
        internal const int MaxInboundMetaDataIdentities = 1024;

        /// <summary>
        /// Admits an inbound metadata identity when a configured
        /// DataSetReader would accept it and the per-connection identity
        /// budget is not exhausted.
        /// </summary>
        private bool AdmitInboundMetaDataIdentity(in DataSetMetaDataKey key)
        {
            if (!IsExpectedMetaDataSource(key.PublisherId, key.DataSetWriterId))
            {
                return false;
            }
            var identity = new InboundMetaDataIdentity(
                key.PublisherId,
                key.WriterGroupId,
                key.DataSetWriterId);
            lock (m_gate)
            {
                if (m_inboundMetaDataIdentities.Contains(identity))
                {
                    return true;
                }
                if (m_inboundMetaDataIdentities.Count < MaxInboundMetaDataIdentities)
                {
                    m_inboundMetaDataIdentities.Add(identity);
                    return true;
                }
            }

            // All identity slots are taken. An unauthenticated entry that
            // nobody announced or used for a while can give up its slot, so
            // that a sender that filled them and went silent does not keep
            // later publishers out. Nothing is evicted here: the announcement
            // may still be refused, and then nobody may lose metadata for it.
            // The identity takes a slot above the limit, which
            // CommitInboundMetaDataIdentity settles once it is registered and
            // ReleaseInboundMetaDataIdentity gives back when it is not.
            if (!m_inboundMetaDataRegistry.HasIdleUnauthenticated())
            {
                return false;
            }
            lock (m_gate)
            {
                m_inboundMetaDataIdentities.Add(identity);
            }
            return true;
        }

        /// <summary>
        /// Called once an admitted announcement is registered. When its
        /// identity took a slot above the limit, the longest idle
        /// unauthenticated entry is evicted now; when there is none any more,
        /// the announcement is withdrawn instead.
        /// </summary>
        private void CommitInboundMetaDataIdentity(in DataSetMetaDataKey key)
        {
            var identity = new InboundMetaDataIdentity(
                key.PublisherId,
                key.WriterGroupId,
                key.DataSetWriterId);
            bool aboveLimit;
            lock (m_gate)
            {
                if (m_evictedMetaDataIdentities.Remove(EvictionFingerprint(key.PublisherId, key.DataSetWriterId)))
                {
                    // Its metadata is back, so it is not requested any more.
                    m_metaDataRecoveryWriterIds.Remove(key.DataSetWriterId);
                }
                aboveLimit = m_inboundMetaDataIdentities.Count > MaxInboundMetaDataIdentities;
            }
            if (aboveLimit && !m_inboundMetaDataRegistry.EvictIdleUnauthenticated(1, in key))
            {
                m_inboundMetaDataRegistry.Remove(in key);
                lock (m_gate)
                {
                    m_inboundMetaDataIdentities.Remove(identity);
                }
            }
        }

        /// <summary>
        /// Called for every unauthenticated entry the registry evicted
        /// because it was idle: its identity slot is released and the
        /// identity is remembered, so that its metadata can be requested
        /// again when its publisher resumes.
        /// </summary>
        private void OnInboundMetaDataEvicted(in DataSetMetaDataKey key)
        {
            ReleaseInboundMetaDataIdentity(in key);
            int fingerprint = EvictionFingerprint(key.PublisherId, key.DataSetWriterId);
            lock (m_gate)
            {
                // Every eviction gets a generation. An identity that was
                // restored and evicted again has an older record in the queue;
                // when that one is pruned, the newer eviction must stay.
                long generation = ++m_evictedMetaDataGeneration;
                m_evictedMetaDataIdentities[fingerprint] = generation;
                m_evictedMetaDataOrder.Enqueue((fingerprint, generation));
                while (m_evictedMetaDataOrder.Count > MaxInboundMetaDataIdentities)
                {
                    (int oldest, long oldestGeneration) = m_evictedMetaDataOrder.Dequeue();
                    if (m_evictedMetaDataIdentities.TryGetValue(oldest, out long current) &&
                        current == oldestGeneration)
                    {
                        m_evictedMetaDataIdentities.Remove(oldest);
                    }
                }
            }
        }

        /// <summary>
        /// Fixed-size record of an evicted identity. The PublisherId is chosen
        /// by the sender and can be a long string, so the identity itself is
        /// not kept once its metadata, and with it its charge to the budget,
        /// is gone. Two identities with the same fingerprint only cause a
        /// metadata request that was not needed.
        /// </summary>
        private static int EvictionFingerprint(PublisherId publisherId, ushort dataSetWriterId)
        {
            return HashCode.Combine(publisherId, dataSetWriterId);
        }

        /// <summary>
        /// Called when a lookup finds no metadata. When the metadata of that
        /// identity was evicted, a DataSetMessage of its publisher cannot be
        /// decoded any more, so its DataSetWriterId is noted for
        /// <see cref="TryRecoverEvictedMetaDataAsync"/>.
        /// </summary>
        private void OnInboundMetaDataLookupMissed(in DataSetMetaDataKey key)
        {
            int fingerprint = EvictionFingerprint(key.PublisherId, key.DataSetWriterId);
            lock (m_gate)
            {
                if (m_evictedMetaDataIdentities.ContainsKey(fingerprint) &&
                    m_metaDataRecoveryWriterIds.Count < MaxMetaDataRecoveryWriterIds)
                {
                    m_metaDataRecoveryWriterIds.Add(key.DataSetWriterId);
                    m_metaDataRecoveryPending = true;
                }
            }
        }

        /// <summary>
        /// Maximum number of DataSetWriterIds one metadata recovery request names.
        /// </summary>
        internal const int MaxMetaDataRecoveryWriterIds = 16;

        /// <summary>
        /// Minimum time between two metadata recovery requests of a connection.
        /// </summary>
        internal static readonly TimeSpan MetaDataRecoveryInterval = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Requests the DataSetMetaData of publishers whose metadata was
        /// evicted and that send again (Part 14 §7.2.4.6.4 discovery request).
        /// Bounded: at most one request per
        /// <see cref="MetaDataRecoveryInterval"/> naming at most
        /// <see cref="MaxMetaDataRecoveryWriterIds"/> writers, because the
        /// messages that trigger it are not authenticated.
        /// </summary>
        internal async ValueTask TryRecoverEvictedMetaDataAsync(CancellationToken cancellationToken)
        {
            ushort[] writerIds;
            lock (m_gate)
            {
                if (m_metaDataRecoveryWriterIds.Count == 0)
                {
                    m_metaDataRecoveryPending = false;
                    return;
                }
                long now = m_timeProvider.GetTimestamp();
                if (m_metaDataRecoveryRequested &&
                    m_timeProvider.GetElapsedTime(m_lastMetaDataRecovery, now) < MetaDataRecoveryInterval)
                {
                    return;
                }
                m_metaDataRecoveryRequested = true;
                m_lastMetaDataRecovery = now;
                writerIds = [.. m_metaDataRecoveryWriterIds];
                m_metaDataRecoveryWriterIds.Clear();
                m_metaDataRecoveryPending = false;
            }
            try
            {
                var request = new UadpDiscoveryRequestMessage
                {
                    PublisherId = PublisherId,
                    DiscoveryType = UadpDiscoveryType.DataSetMetaData,
                    DataSetWriterIds = writerIds
                };
                await SendNetworkMessageAsync(request, cancellationToken).ConfigureAwait(false);
                m_logger.RequestedEvictedMetadata(Name, writerIds.Length);
            }
            catch (Exception ex) when (
                ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Not every transport and encoding can carry a discovery
                // request; the metadata then returns with the next announcement.
                m_logger.EvictedMetadataRequestFailed(ex, Name);
            }
        }

        /// <summary>
        /// Gives back the identity slot reserved by
        /// <see cref="AdmitInboundMetaDataIdentity"/> when the announcement was
        /// not registered, so that rejected announcements cannot use up the
        /// identity budget of the connection.
        /// </summary>
        private void ReleaseInboundMetaDataIdentity(in DataSetMetaDataKey key)
        {
            if (m_inboundMetaDataRegistry.ContainsLocal(in key))
            {
                // An earlier announcement of this identity is registered.
                return;
            }
            var identity = new InboundMetaDataIdentity(
                key.PublisherId,
                key.WriterGroupId,
                key.DataSetWriterId);
            lock (m_gate)
            {
                m_inboundMetaDataIdentities.Remove(identity);
            }
        }

        private bool IsExpectedMetaDataSource(PublisherId publisherId, ushort dataSetWriterId)
        {
            for (int i = 0; i < m_readerGroups.Count; i++)
            {
                ArrayOf<IDataSetReader> readers = m_readerGroups[i].DataSetReaders;
                for (int j = 0; j < readers.Count; j++)
                {
                    if (readers[j] is not DataSetReader reader)
                    {
                        continue;
                    }
                    if (reader.DataSetWriterId != 0 && reader.DataSetWriterId != dataSetWriterId)
                    {
                        continue;
                    }
                    PublisherId expected = reader.ExpectedPublisherId;
                    if (expected.IsNull ||
                        expected.Equals(publisherId) ||
                        (expected.Type is PublisherIdType.Byte or PublisherIdType.UInt16 or
                            PublisherIdType.UInt32 or PublisherIdType.UInt64 &&
                            !publisherId.IsNull &&
                            string.Equals(expected.ToString(), publisherId.ToString(), StringComparison.Ordinal)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Decides whether an inbound metadata identity may be registered.
        /// </summary>
        /// <param name="key">Identity of the inbound metadata.</param>
        /// <returns><see langword="true"/> to register it.</returns>
        internal delegate bool InboundMetaDataAdmission(in DataSetMetaDataKey key);

        /// <summary>
        /// Notified when an admitted inbound metadata identity was not registered.
        /// </summary>
        /// <param name="key">Identity of the inbound metadata.</param>
        internal delegate void InboundMetaDataRelease(in DataSetMetaDataKey key);

        /// <summary>
        /// Static counterpart of <see cref="TryRouteInboundMetaData(PubSubNetworkMessage, bool, int)"/>
        /// used by tests and by the receive loop. Dispatches the
        /// JSON / UADP metadata variants into the supplied registry.
        /// </summary>
        /// <param name="registry">Target registry.</param>
        /// <param name="message">Decoded NetworkMessage.</param>
        /// <param name="logger">Logger for diagnostic events.</param>
        /// <param name="authenticated">
        /// <see langword="true"/> when the frame carried verified message
        /// security. Only then is an older MajorVersion discarded as
        /// stale; for unauthenticated frames the latest announcement
        /// replaces the entry, so a forged announcement with a far-future
        /// MajorVersion cannot pin the registry and shadow the real
        /// publisher's metadata.
        /// </param>
        /// <param name="admit">Optional admission check; identities it
        /// rejects are not registered.</param>
        /// <param name="frameLength">Length in bytes of the frame that
        /// carried the metadata.</param>
        /// <param name="release">Optional notification that an admitted
        /// identity was not registered.</param>
        /// <param name="registered">Optional notification that an admitted
        /// identity was registered.</param>
        /// <returns>Whether the message was recognised as metadata.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        internal static bool TryRouteInboundMetaData(
            IDataSetMetaDataRegistry registry,
            PubSubNetworkMessage message,
            ILogger logger,
            bool authenticated = false,
            InboundMetaDataAdmission? admit = null,
            int frameLength = 0,
            InboundMetaDataRelease? release = null,
            InboundMetaDataRelease? registered = null)
        {
            if (registry is null)
            {
                throw new ArgumentNullException(nameof(registry));
            }
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            PublisherId publisherId = message.PublisherId;

            DataSetMetaDataType? meta;
            ushort writerId;
            Uuid classId;
            switch (message)
            {
                case JsonMetaDataMessage json:
                    meta = json.MetaDataPayload ?? json.MetaData;
                    writerId = json.DataSetWriterId;
                    classId = json.DataSetClassId;
                    break;
                case UadpDiscoveryResponseMessage uadp
                    when uadp.DiscoveryType == UadpDiscoveryType.DataSetMetaData &&
                        uadp.DataSetMetaData is not null:
                    meta = uadp.DataSetMetaData;
                    writerId = uadp.DataSetWriterId;
                    classId = uadp.DataSetClassId;
                    break;
                default:
                    return false;
            }

            if (meta is null)
            {
                return true;
            }

            var key = new DataSetMetaDataKey(
                publisherId,
                0,
                writerId,
                classId,
                meta.ConfigurationVersion?.MajorVersion ?? 0);

            if (admit is not null && !admit(in key))
            {
                logger?.IgnoringUnexpectedInboundMetadata(writerId);
                return true;
            }

            MetaDataMatchResult existing = registry.TryGet(in key, out DataSetMetaDataType? current);
            if (authenticated &&
                existing == MetaDataMatchResult.MajorVersionMismatch &&
                current?.ConfigurationVersion is { } currentVersion &&
                currentVersion.MajorVersion > key.MajorVersion &&
                (registry is not DataSetMetaDataRegistry memoryRegistry || memoryRegistry.IsAuthenticated(in key)))
            {
                logger?.DiscardingStaleInboundMetadata(writerId, key.MajorVersion, currentVersion.MajorVersion);
                return true;
            }

            try
            {
                if (registry is DataSetMetaDataRegistry scopedRegistry)
                {
                    if (!scopedRegistry.RegisterReceived(in key, meta, authenticated, frameLength))
                    {
                        release?.Invoke(in key);
                        return true;
                    }
                }
                else
                {
                    registry.Register(in key, meta);
                }
                registered?.Invoke(in key);
                logger?.RegisteredInboundMetadata(writerId, key.MajorVersion);
            }
            catch (Exception ex)
            {
                logger?.InboundMetadataRegistrationFailed(ex, writerId);
                release?.Invoke(in key);
            }
            return true;
        }

        private void RegisterDiscoveryCollector(PubSubDiscoveryCollector collector)
        {
            lock (m_gate)
            {
                m_discoveryCollectors.Add(collector);
            }
        }

        private void UnregisterDiscoveryCollector(PubSubDiscoveryCollector collector)
        {
            lock (m_gate)
            {
                _ = m_discoveryCollectors.Remove(collector);
            }
        }

        private PubSubNetworkMessage CreateActionRequestMessage(
            PubSubActionRequest request,
            PubSubActionTarget target,
            ushort requestId,
            ByteString correlationData)
        {
            if (TransportProfileFamily(TransportProfileUri) == "Json")
            {
                return new PubSubJsonActionNetworkMessage
                {
                    MessageId = Guid.NewGuid().ToString("N"),
                    PublisherId = PublisherId,
                    ResponseAddress = request.ResponseAddress,
                    CorrelationData = correlationData,
                    TimeoutHint = request.TimeoutHint,
                    Messages =
                    [
                        new ExtensionObject(new JsonActionRequestMessage
                        {
                            DataSetWriterId = target.DataSetWriterId,
                            ActionTargetId = target.ActionTargetId,
                            MessageType = "ua-action-request",
                            RequestId = requestId,
                            ActionState = ActionState.Executing
                        })
                    ]
                };
            }

            return new UadpActionRequestMessage
            {
                PublisherId = PublisherId,
                DataSetWriterId = target.DataSetWriterId,
                ActionTargetId = target.ActionTargetId,
                RequestId = requestId,
                ActionState = ActionState.Executing,
                ResponseAddress = request.ResponseAddress,
                CorrelationData = correlationData,
                TimeoutHint = request.TimeoutHint,
                Payload = request.InputFields
            };
        }

        private PubSubActionResponse ToActionResponse(UadpActionResponseMessage response)
        {
            return new PubSubActionResponse
            {
                Target = new PubSubActionTarget
                {
                    ConnectionName = Name,
                    DataSetWriterId = response.DataSetWriterId,
                    ActionTargetId = response.ActionTargetId
                },
                RequestId = response.RequestId,
                CorrelationData = response.CorrelationData,
                StatusCode = response.Status,
                ActionState = response.ActionState,
                OutputFields = response.Payload
            };
        }

        private ushort ResolveActionTargetId(PubSubActionTarget target)
        {
            if (target.ActionTargetId != 0 || string.IsNullOrEmpty(target.ActionName))
            {
                return target.ActionTargetId;
            }
            for (int groupIndex = 0; groupIndex < m_writerGroups.Count; groupIndex++)
            {
                WriterGroup group = m_writerGroups[groupIndex];
                for (int writerIndex = 0; writerIndex < group.DataSetWriters.Count; writerIndex++)
                {
                    IDataSetWriter writer = group.DataSetWriters[writerIndex];
                    if (writer.DataSetWriterId != target.DataSetWriterId)
                    {
                        continue;
                    }
                    if (writer.PublishedDataSet is PublishedDataSet publishedDataSet &&
                        TryGetPublishedAction(
                            publishedDataSet.Configuration,
                            out PublishedActionDataType? action))
                    {
                        if (action!.ActionTargets.IsNull)
                        {
                            continue;
                        }
                        for (int i = 0; i < action.ActionTargets.Count; i++)
                        {
                            ActionTargetDataType actionTarget = action.ActionTargets[i];
                            if (string.Equals(
                                actionTarget.Name,
                                target.ActionName,
                                StringComparison.Ordinal))
                            {
                                return actionTarget.ActionTargetId;
                            }
                        }
                    }
                }
            }
            throw new InvalidOperationException(
                "The requested Action target name could not be resolved.");
        }

        private static bool TryGetPublishedAction(
            PublishedDataSetDataType publishedDataSet,
            out PublishedActionDataType? action)
        {
            action = null;
            if (publishedDataSet.DataSetSource.IsNull)
            {
                return false;
            }
            if (publishedDataSet.DataSetSource.TryGetValue(out PublishedActionMethodDataType? methodAction))
            {
                action = methodAction;
                return true;
            }
            if (publishedDataSet.DataSetSource.TryGetValue(out PublishedActionDataType? publishedAction))
            {
                action = publishedAction;
                return true;
            }
            return false;
        }

        private ushort NewActionRequestId()
        {
            return unchecked((ushort)Interlocked.Increment(ref m_actionRequestId));
        }

        private static ByteString CreateCorrelationData(ushort requestId)
        {
            byte[] bytes = new byte[18];
            byte[] guidBytes = Guid.NewGuid().ToByteArray();
            Buffer.BlockCopy(guidBytes, 0, bytes, 0, guidBytes.Length);
            bytes[16] = (byte)(requestId & 0xff);
            bytes[17] = (byte)(requestId >> 8);
            return new ByteString(bytes);
        }

        private void RouteInboundDiscoveryResponse(UadpDiscoveryResponseMessage response)
        {
            PubSubDiscoveryCollector[] collectors;
            lock (m_gate)
            {
                collectors = [.. m_discoveryCollectors];
            }
            for (int i = 0; i < collectors.Length; i++)
            {
                collectors[i].TryAdd(response);
            }
        }

        private void RegisterPendingAction(PendingActionRequest pending)
        {
            lock (m_gate)
            {
                m_pendingActions[pending.Key] = pending;
            }
        }

        private void UnregisterPendingAction(ActionCorrelationKey key)
        {
            lock (m_gate)
            {
                _ = m_pendingActions.Remove(key);
            }
        }

        private void RouteInboundActionResponse(UadpActionResponseMessage response)
        {
            var key = new ActionCorrelationKey(response.RequestId, response.CorrelationData);
            PendingActionRequest? pending;
            lock (m_gate)
            {
                _ = m_pendingActions.TryGetValue(key, out pending);
            }
            pending?.TryComplete(ToActionResponse(response));
        }

        private async ValueTask<bool> TryRouteJsonActionAsync(
            PubSubJsonActionNetworkMessage message,
            CancellationToken cancellationToken)
        {
            bool handled = false;
            for (int i = 0; i < message.Messages.Count; i++)
            {
                if (!message.Messages[i].TryGetValue(out IEncodeable? body))
                {
                    continue;
                }
                if (body is JsonActionResponseMessage response)
                {
                    RouteInboundJsonActionResponse(message, response);
                    handled = true;
                    continue;
                }
                if (body is JsonActionRequestMessage request)
                {
                    await TryRespondToJsonActionRequestAsync(message, request, cancellationToken)
                        .ConfigureAwait(false);
                    handled = true;
                }
            }
            return handled;
        }

        private void RouteInboundJsonActionResponse(
            PubSubJsonActionNetworkMessage message,
            JsonActionResponseMessage response)
        {
            var key = new ActionCorrelationKey(response.RequestId, message.CorrelationData);
            PendingActionRequest? pending;
            lock (m_gate)
            {
                _ = m_pendingActions.TryGetValue(key, out pending);
            }
            pending?.TryComplete(new PubSubActionResponse
            {
                Target = new PubSubActionTarget
                {
                    DataSetWriterId = response.DataSetWriterId,
                    ActionTargetId = response.ActionTargetId
                },
                RequestId = response.RequestId,
                CorrelationData = message.CorrelationData,
                StatusCode = response.Status,
                ActionState = response.ActionState,
                OutputFields = []
            });
        }

        private async ValueTask TryRespondToActionRequestAsync(
            UadpActionRequestMessage request,
            CancellationToken cancellationToken)
        {
            ActionResponder? responder = ResolveActionHandler(
                request.DataSetWriterId,
                request.ActionTargetId,
                actionName: string.Empty);
            if (responder is null)
            {
                if (!RequiresInboundSecurity)
                {
                    RecordSecurityFailure(
                        StatusCodes.BadSecurityModeRejected,
                        "No matching PubSub Action responder permits this unsecured request.");
                }
                return;
            }
            // Fail-closed (SA-ACT-01): an unsecured connection may dispatch only
            // to the specific responder that explicitly opted into unsecured
            // requests. One permissive responder must never weaken its peers.
            if (!RequiresInboundSecurity && !responder.AllowUnsecured)
            {
                RecordSecurityFailure(
                    StatusCodes.BadSecurityModeRejected,
                    "Refusing to serve a PubSub Action request on a connection that " +
                    "does not require message security. Configure Sign/SignAndEncrypt " +
                    "or explicitly allow this Action responder to serve unsecured requests.");
                return;
            }
            // Validate the requestor-supplied response topic before the handler
            // runs (SA-ACT-03): never execute the action when the response would
            // be reflected to an out-of-policy address.
            if (!IsResponseAddressAllowed(
                responder,
                request.DataSetWriterId,
                request.ActionTargetId,
                request.ResponseAddress))
            {
                return;
            }
            PubSubActionHandlerResult result = await InvokeActionHandlerAsync(
                responder.Handler,
                new PubSubActionInvocation
                {
                    Target = new PubSubActionTarget
                    {
                        ConnectionName = Name,
                        DataSetWriterId = request.DataSetWriterId,
                        ActionTargetId = request.ActionTargetId
                    },
                    RequestId = request.RequestId,
                    CorrelationData = request.CorrelationData,
                    InputFields = request.Payload,
                    ResponseAddress = request.ResponseAddress,
                    TimeoutHint = request.TimeoutHint
                },
                cancellationToken).ConfigureAwait(false);

            var response = new UadpActionResponseMessage
            {
                PublisherId = PublisherId,
                DataSetWriterId = request.DataSetWriterId,
                ActionTargetId = request.ActionTargetId,
                RequestId = request.RequestId,
                CorrelationData = request.CorrelationData,
                Status = result.StatusCode,
                ActionState = ActionState.Done,
                Payload = result.OutputFields
            };
            await SendActionResponseAsync(
                response, request.ResponseAddress, request.DataSetWriterId, cancellationToken)
                .ConfigureAwait(false);
        }

        private async ValueTask TryRespondToJsonActionRequestAsync(
            PubSubJsonActionNetworkMessage message,
            JsonActionRequestMessage request,
            CancellationToken cancellationToken)
        {
            ActionResponder? responder = ResolveActionHandler(
                request.DataSetWriterId,
                request.ActionTargetId,
                actionName: string.Empty);
            if (responder is null)
            {
                RecordSecurityFailure(
                    StatusCodes.BadSecurityModeRejected,
                    "No matching JSON PubSub Action responder permits this unsecured request.");
                return;
            }
            // JSON Action frames carry no UADP message security. Apply the
            // unsecured opt-in of the resolved responder, not a connection-wide
            // flag that could be enabled by an unrelated responder.
            if (!responder.AllowUnsecured)
            {
                RecordSecurityFailure(
                    StatusCodes.BadSecurityModeRejected,
                    "Refusing to serve a JSON PubSub Action request: this responder " +
                    "does not allow unsecured requests.");
                return;
            }
            // Validate the requestor-supplied response topic before the handler
            // runs (SA-ACT-03). JSON Action frames travel over topic-based
            // transports (MQTT), so the response address is attacker-controlled.
            if (!IsResponseAddressAllowed(
                responder,
                request.DataSetWriterId,
                request.ActionTargetId,
                message.ResponseAddress))
            {
                return;
            }
            PubSubActionHandlerResult result = await InvokeActionHandlerAsync(
                responder.Handler,
                new PubSubActionInvocation
                {
                    Target = new PubSubActionTarget
                    {
                        ConnectionName = Name,
                        DataSetWriterId = request.DataSetWriterId,
                        ActionTargetId = request.ActionTargetId
                    },
                    RequestId = request.RequestId,
                    CorrelationData = message.CorrelationData,
                    InputFields = [],
                    ResponseAddress = message.ResponseAddress,
                    TimeoutHint = message.TimeoutHint
                },
                cancellationToken).ConfigureAwait(false);

            var responseBody = new JsonActionResponseMessage
            {
                DataSetWriterId = request.DataSetWriterId,
                ActionTargetId = request.ActionTargetId,
                MessageType = "ua-action-response",
                RequestId = request.RequestId,
                ActionState = ActionState.Done,
                Status = result.StatusCode
            };
            var response = new PubSubJsonActionNetworkMessage
            {
                MessageId = Guid.NewGuid().ToString("N"),
                PublisherId = PublisherId,
                CorrelationData = message.CorrelationData,
                Messages = [new ExtensionObject(responseBody)]
            };
            await SendActionResponseAsync(
                response, message.ResponseAddress, request.DataSetWriterId, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Sends an Action response from the receive loop. The response is built
        /// from requestor-controlled input (CorrelationData, ResponseAddress), so a
        /// response that cannot be encoded, secured or sent is dropped and logged:
        /// it must never end the receive loop of the connection.
        /// </summary>
        private async ValueTask SendActionResponseAsync(
            PubSubNetworkMessage response,
            string? responseAddress,
            ushort dataSetWriterId,
            CancellationToken cancellationToken)
        {
            try
            {
                await SendNetworkMessageAsync(response, responseAddress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // An encoder or transport may cancel its own operation (for
                // example on a send timeout); only cancellation of the
                // connection itself ends the receive loop. The requestor is
                // not necessarily authenticated and can repeat a request that
                // cannot be answered at packet rate, so the warning is emitted
                // for the 1st, 2nd, 4th, 8th ... dropped response only.
                long dropped = Interlocked.Increment(ref m_actionResponsesNotSent);
                if ((dropped & (dropped - 1)) == 0)
                {
                    m_logger.ActionResponseNotSent(ex, dataSetWriterId, Name, dropped);
                }
            }
        }

        private async ValueTask<PubSubActionHandlerResult> InvokeActionHandlerAsync(
            IPubSubActionHandler handler,
            PubSubActionInvocation invocation,
            CancellationToken cancellationToken)
        {
            try
            {
                return await handler.HandleAsync(invocation, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.ActionHandlerThrew(ex, invocation.Target.DataSetWriterId, invocation.Target.ActionTargetId);
                return new PubSubActionHandlerResult
                {
                    StatusCode = StatusCodes.BadUnexpectedError
                };
            }
        }

        private ActionResponder? ResolveActionHandler(
            ushort dataSetWriterId,
            ushort actionTargetId,
            string actionName)
        {
            lock (m_gate)
            {
                if (m_actionHandlers.TryGetValue(
                    new ActionHandlerKey(dataSetWriterId, actionTargetId, actionName),
                    out ActionResponder? exact))
                {
                    return exact;
                }
                if (m_actionHandlers.TryGetValue(
                    new ActionHandlerKey(dataSetWriterId, actionTargetId, string.Empty),
                    out ActionResponder? byId))
                {
                    return byId;
                }
            }
            return null;
        }

        private bool IsResponseAddressAllowed(
            ActionResponder responder,
            ushort dataSetWriterId,
            ushort actionTargetId,
            string? responseAddress)
        {
            bool transportUsesTopics;
            lock (m_gate)
            {
                transportUsesTopics = m_transport is IPubSubTopicProvider;
            }
            var context = new PubSubResponseAddressContext
            {
                ConnectionName = Name,
                DataSetWriterId = dataSetWriterId,
                ActionTargetId = actionTargetId,
                ResponseAddress = responseAddress,
                TransportUsesTopics = transportUsesTopics
            };
            if (responder.ResponseAddressPolicy.IsAllowed(in context))
            {
                return true;
            }
            RecordSecurityFailure(
                StatusCodes.BadSecurityModeRejected,
                "Refusing to publish a PubSub Action response to the " +
                "requestor-supplied address '" +
                (responseAddress ?? string.Empty) +
                "' for writer " +
                dataSetWriterId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                ", target " +
                actionTargetId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                ": it does not match the configured response-address policy (" +
                responder.ResponseAddressPolicy.Description +
                "). An attacker can otherwise turn the responder into a publishing " +
                "proxy by choosing an arbitrary topic.");
            return false;
        }

        private async ValueTask TryRespondToDiscoveryRequestAsync(
            UadpDiscoveryRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (ShouldDiscardDuplicateProbe(request))
            {
                return;
            }
            switch (request.DiscoveryType)
            {
                case UadpDiscoveryType.DataSetMetaData:
                    await SendDataSetMetaDataDiscoveryResponsesAsync(request, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case UadpDiscoveryType.DataSetWriterConfiguration:
                    await SendWriterConfigurationDiscoveryResponsesAsync(request, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case UadpDiscoveryType.PublisherEndpoints:
                    await SendPublisherEndpointsDiscoveryResponseAsync(cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case UadpDiscoveryType.ApplicationInformation:
                    await SendDiscoveryResponseAsync(
                        CreateApplicationInformationDiscoveryMessage(),
                        cancellationToken).ConfigureAwait(false);
                    break;
                case UadpDiscoveryType.PubSubConnection:
                    await SendPubSubConnectionDiscoveryResponseAsync(
                        request.ProbeFilter,
                        cancellationToken).ConfigureAwait(false);
                    break;
                case UadpDiscoveryType.Probe:
                    await RespondToGenericProbeAsync(request, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }

        private async ValueTask RespondToGenericProbeAsync(
            UadpDiscoveryRequestMessage request,
            CancellationToken cancellationToken)
        {
            UadpDiscoveryProbeFilter? filter = request.ProbeFilter;
            if (filter?.WriterGroupId is ushort writerGroupId)
            {
                await SendWriterGroupConfigurationDiscoveryResponseAsync(
                    writerGroupId,
                    includeDataSetWriters: filter.IncludeDataSetWriters,
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            await SendDiscoveryResponseAsync(CreateApplicationInformationDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);
            await SendPublisherEndpointsDiscoveryResponseAsync(cancellationToken).ConfigureAwait(false);
            await SendPubSubConnectionDiscoveryResponseAsync(filter, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask SendDiscoveryResponseAsync(
            UadpDiscoveryResponseMessage response,
            CancellationToken cancellationToken)
        {
            if (ShouldThrottleDiscoveryResponse(response))
            {
                return;
            }
            string? topic = ResolveDiscoveryTopic(response);
            if (topic is null && CurrentTransport is IPubSubTopicProvider)
            {
                return;
            }
            try
            {
                await SendDiscoveryMessageAsync(response, topic, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A discovery message that cannot be secured or sent, for example while
                // no security key is available, must neither fail the start of the
                // connection nor end its receive loop.
                m_logger.DiscoveryMessageNotSent(ex, response.DiscoveryType, Name);
            }
        }

        private async ValueTask SendDiscoveryMessageAsync(
            UadpDiscoveryResponseMessage response,
            string? topic,
            CancellationToken cancellationToken)
        {
            PubSubNetworkMessage networkMessage = ConvertDiscoveryMessageForTransport(response);
            INetworkMessageEncoder? encoder = ResolveEncoder();
            if (ShouldUseDiscoveryAnnouncementDestination(
                    response,
                    out IPubSubDiscoveryAnnouncementTransport? announcementTransport) &&
                encoder is not null)
            {
                var context = new PubSubNetworkMessageContext(
                    ServiceMessageContext.CreateEmpty(m_telemetry),
                    m_metaDataRegistry,
                    m_diagnostics,
                    m_timeProvider);
                NoncePermit permit = await GetNoncePermitAsync(networkMessage, null, cancellationToken)
                    .ConfigureAwait(false);
                if (!permit.CanPublish)
                {
                    return;
                }
                ReadOnlyMemory<byte>? payload = await EncodeOutboundAsync(
                    networkMessage,
                    encoder,
                    context,
                    permit,
                    cancellationToken).ConfigureAwait(false);
                if (payload is null || !await HasCurrentFenceAsync(permit, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
                await announcementTransport!.SendDiscoveryAnnouncementAsync(payload.Value, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            await SendNetworkMessageAsync(networkMessage, topic, cancellationToken).ConfigureAwait(false);
        }

        private bool ShouldDiscardDuplicateProbe(UadpDiscoveryRequestMessage request)
        {
            DiscoveryThrottleKey key = CreateThrottleKey(request);
            long now = m_timeProvider.GetTimestamp();
            lock (m_gate)
            {
                if (m_discoveryProbeDedup.TryGetValue(key, out long last) &&
                    m_timeProvider.GetElapsedTime(last, now) < TimeSpan.FromMilliseconds(500))
                {
                    return true;
                }
                m_discoveryProbeDedup[key] = now;
                return false;
            }
        }

        private bool ShouldThrottleDiscoveryResponse(UadpDiscoveryResponseMessage response)
        {
            DiscoveryThrottleKey key = CreateThrottleKey(response);
            long now = m_timeProvider.GetTimestamp();
            lock (m_gate)
            {
                if (m_discoveryResponseThrottle.TryGetValue(key, out long last) &&
                    m_timeProvider.GetElapsedTime(last, now) < TimeSpan.FromMilliseconds(500))
                {
                    return true;
                }
                m_discoveryResponseThrottle[key] = now;
                return false;
            }
        }

        private bool ShouldUseDiscoveryAnnouncementDestination(
            UadpDiscoveryResponseMessage response,
            out IPubSubDiscoveryAnnouncementTransport? transport)
        {
            transport = CurrentTransport as IPubSubDiscoveryAnnouncementTransport;
            if (transport is null)
            {
                return false;
            }
            return response.DiscoveryType is UadpDiscoveryType.ApplicationInformation
                or UadpDiscoveryType.PublisherEndpoints
                or UadpDiscoveryType.PubSubConnection;
        }

        private PubSubNetworkMessage ConvertDiscoveryMessageForTransport(
            UadpDiscoveryResponseMessage response)
        {
            if (TransportProfileFamily(TransportProfileUri) != "Json")
            {
                return response;
            }
            // The MessageId of every JSON discovery message is a globally
            // unique identifier (Part 14 §7.2.5.5 Tables 188-192), so it is
            // left empty for the encoder to generate instead of reusing the
            // discovery sequence number.
            DataSetMetaDataType? metaData = response.DataSetMetaData ?? response.MetaData;
            if (response.DiscoveryType == UadpDiscoveryType.DataSetMetaData && metaData is not null)
            {
                ResolveWriterNames(
                    response.WriterGroupId,
                    response.DataSetWriterId,
                    out string writerGroupName,
                    out string dataSetWriterName);
                return new JsonMetaDataMessage
                {
                    PublisherId = response.PublisherId,
                    WriterGroupId = response.WriterGroupId,
                    DataSetWriterId = response.DataSetWriterId,
                    WriterGroupName = writerGroupName,
                    DataSetWriterName = dataSetWriterName,
                    DataSetClassId = response.DataSetClassId,
                    MetaData = metaData,
                    MetaDataPayload = metaData
                };
            }
            return new JsonDiscoveryMessage
            {
                PublisherId = response.PublisherId,
                DiscoveryType = response.DiscoveryType,
                ApplicationInformation = response.ApplicationInformation,
                ApplicationStatus = response.ApplicationStatus,
                Connection = response.Connection is null
                    ? null
                    : ToJsonDiscoveryConnection(response.Connection),
                DataSetWriterId = response.DataSetWriterId,
                WriterConfiguration = response.WriterConfiguration,
                DataSetWriterIds = [.. response.DataSetWriterIds],
                MetaData = response.MetaData,
                PublisherEndpoints = [.. response.PublisherEndpoints],
                Status = response.StatusCode
            };
        }

        /// <summary>
        /// Returns a copy of <paramref name="connection"/> without the
        /// content Part 14 §7.2.5.5.6 Table 192 excludes from a
        /// <c>ua-connection</c> message: the ReaderGroups, the Address and
        /// the configuration properties of the connection, its
        /// WriterGroups and their DataSetWriters.
        /// </summary>
        /// <param name="connection">Connection configuration.</param>
        /// <returns>The reduced copy.</returns>
        private static PubSubConnectionDataType ToJsonDiscoveryConnection(
            PubSubConnectionDataType connection)
        {
            var result = (PubSubConnectionDataType)connection.Clone();
            result.Address = ExtensionObject.Null;
            result.ConnectionProperties = [];
            result.ReaderGroups = [];
            if (!result.WriterGroups.IsNull)
            {
                foreach (WriterGroupDataType group in result.WriterGroups)
                {
                    group.GroupProperties = [];
                    if (group.DataSetWriters.IsNull)
                    {
                        continue;
                    }
                    foreach (DataSetWriterDataType writer in group.DataSetWriters)
                    {
                        writer.DataSetWriterProperties = [];
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Looks up the WriterGroup and DataSetWriter names that
        /// Part 14 §7.2.5.5.2 Table 188 requires on a <c>ua-metadata</c>
        /// message.
        /// </summary>
        /// <param name="writerGroupId">WriterGroupId, when known.</param>
        /// <param name="dataSetWriterId">DataSetWriterId.</param>
        /// <param name="writerGroupName">The WriterGroup name, or empty.</param>
        /// <param name="dataSetWriterName">The DataSetWriter name, or empty.</param>
        private void ResolveWriterNames(
            ushort? writerGroupId,
            ushort dataSetWriterId,
            out string writerGroupName,
            out string dataSetWriterName)
        {
            for (int groupIndex = 0; groupIndex < m_writerGroups.Count; groupIndex++)
            {
                WriterGroup group = m_writerGroups[groupIndex];
                if (writerGroupId is ushort id && group.WriterGroupId != id)
                {
                    continue;
                }
                for (int writerIndex = 0; writerIndex < group.DataSetWriters.Count; writerIndex++)
                {
                    IDataSetWriter writer = group.DataSetWriters[writerIndex];
                    if (writer.DataSetWriterId == dataSetWriterId)
                    {
                        writerGroupName = group.Name ?? string.Empty;
                        dataSetWriterName = writer.Name ?? string.Empty;
                        return;
                    }
                }
            }
            writerGroupName = string.Empty;
            dataSetWriterName = string.Empty;
        }

        private string? ResolveDiscoveryTopic(UadpDiscoveryResponseMessage response)
        {
            IPubSubTransport? transport;
            lock (m_gate)
            {
                transport = m_transport;
            }
            if (transport is not IPubSubTopicProvider provider)
            {
                return null;
            }
            return ResolveDiscoveryTopic(response, provider, PublisherId);
        }

        internal static string? ResolveDiscoveryTopic(
            UadpDiscoveryResponseMessage response,
            IPubSubTopicProvider provider,
            PublisherId publisherId)
        {
            if (response is null)
            {
                throw new ArgumentNullException(nameof(response));
            }
            if (provider is null)
            {
                throw new ArgumentNullException(nameof(provider));
            }

            return response.DiscoveryType switch
            {
                UadpDiscoveryType.ApplicationInformation when response.ApplicationStatus is not null =>
                    provider.BuildDiscoveryTopic(publisherId, MqttStatusSegment),
                UadpDiscoveryType.ApplicationInformation =>
                    provider.BuildDiscoveryTopic(publisherId, MqttApplicationSegment),
                UadpDiscoveryType.PublisherEndpoints =>
                    provider.BuildDiscoveryTopic(publisherId, MqttEndpointsSegment),
                UadpDiscoveryType.PubSubConnection =>
                    provider.BuildDiscoveryTopic(publisherId, MqttConnectionSegment),
                UadpDiscoveryType.DataSetMetaData when response.WriterGroupId is ushort writerGroupId =>
                    provider.BuildMetaDataTopic(
                        publisherId,
                        writerGroupId,
                        response.DataSetWriterId),
                _ => null
            };
        }

        private async ValueTask SendDataSetMetaDataDiscoveryResponsesAsync(
            UadpDiscoveryRequestMessage request,
            CancellationToken cancellationToken)
        {
            for (int groupIndex = 0; groupIndex < m_writerGroups.Count; groupIndex++)
            {
                WriterGroup group = m_writerGroups[groupIndex];
                for (int writerIndex = 0; writerIndex < group.DataSetWriters.Count; writerIndex++)
                {
                    IDataSetWriter writer = group.DataSetWriters[writerIndex];
                    if (!MatchesWriterId(request.DataSetWriterIds, writer.DataSetWriterId))
                    {
                        continue;
                    }
                    DataSetMetaDataType? metaData = writer.PublishedDataSet.MetaData;
                    if (metaData is null)
                    {
                        continue;
                    }
                    var response = new UadpDiscoveryResponseMessage
                    {
                        PublisherId = PublisherId,
                        WriterGroupId = group.WriterGroupId,
                        DataSetWriterId = writer.DataSetWriterId,
                        DataSetClassId = metaData.DataSetClassId == Guid.Empty
                            ? Uuid.Empty
                            : new Uuid(metaData.DataSetClassId),
                        DiscoveryType = UadpDiscoveryType.DataSetMetaData,
                        DataSetMetaData = metaData,
                        SequenceNumber = NewDiscoverySequenceNumber(),
                        StatusCode = StatusCodes.Good
                    };
                    await SendDiscoveryResponseAsync(response, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async ValueTask SendWriterConfigurationDiscoveryResponsesAsync(
            UadpDiscoveryRequestMessage request,
            CancellationToken cancellationToken)
        {
            for (int groupIndex = 0; groupIndex < m_writerGroups.Count; groupIndex++)
            {
                WriterGroup group = m_writerGroups[groupIndex];
                var writerIds = new List<ushort>();
                var writerConfigs = new List<DataSetWriterDataType>();
                for (int writerIndex = 0; writerIndex < group.DataSetWriters.Count; writerIndex++)
                {
                    IDataSetWriter writer = group.DataSetWriters[writerIndex];
                    if (!MatchesWriterId(request.DataSetWriterIds, writer.DataSetWriterId))
                    {
                        continue;
                    }
                    writerIds.Add(writer.DataSetWriterId);
                    writerConfigs.Add((DataSetWriterDataType)writer.Configuration.Clone());
                }
                if (writerIds.Count == 0)
                {
                    continue;
                }

                var groupConfiguration = (WriterGroupDataType)group.Configuration.Clone();
                groupConfiguration.DataSetWriters = [.. writerConfigs];
                var response = new UadpDiscoveryResponseMessage
                {
                    PublisherId = PublisherId,
                    WriterGroupId = group.WriterGroupId,
                    DiscoveryType = UadpDiscoveryType.DataSetWriterConfiguration,
                    DataSetWriterIds = [.. writerIds],
                    WriterConfiguration = groupConfiguration,
                    SequenceNumber = NewDiscoverySequenceNumber(),
                    StatusCode = StatusCodes.Good
                };
                await SendDiscoveryResponseAsync(response, cancellationToken).ConfigureAwait(false);
            }
        }

        private async ValueTask SendWriterGroupConfigurationDiscoveryResponseAsync(
            ushort writerGroupId,
            bool includeDataSetWriters,
            CancellationToken cancellationToken)
        {
            for (int groupIndex = 0; groupIndex < m_writerGroups.Count; groupIndex++)
            {
                WriterGroup group = m_writerGroups[groupIndex];
                if (group.WriterGroupId != writerGroupId)
                {
                    continue;
                }
                var groupConfiguration = (WriterGroupDataType)group.Configuration.Clone();
                var writerIds = new List<ushort>();
                if (includeDataSetWriters)
                {
                    var writerConfigs = new List<DataSetWriterDataType>();
                    for (int writerIndex = 0; writerIndex < group.DataSetWriters.Count; writerIndex++)
                    {
                        IDataSetWriter writer = group.DataSetWriters[writerIndex];
                        writerIds.Add(writer.DataSetWriterId);
                        writerConfigs.Add((DataSetWriterDataType)writer.Configuration.Clone());
                    }
                    groupConfiguration.DataSetWriters = [.. writerConfigs];
                }
                else
                {
                    groupConfiguration.DataSetWriters = [];
                }
                var response = new UadpDiscoveryResponseMessage
                {
                    PublisherId = PublisherId,
                    WriterGroupId = group.WriterGroupId,
                    DiscoveryType = UadpDiscoveryType.DataSetWriterConfiguration,
                    DataSetWriterIds = [.. writerIds],
                    WriterConfiguration = groupConfiguration,
                    SequenceNumber = NewDiscoverySequenceNumber(),
                    StatusCode = StatusCodes.Good
                };
                await SendDiscoveryResponseAsync(response, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        internal ValueTask AnnounceWriterGroupConfigurationAsync(
            ushort writerGroupId,
            CancellationToken cancellationToken = default)
        {
            return SendWriterGroupConfigurationDiscoveryResponseAsync(
                writerGroupId,
                includeDataSetWriters: true,
                cancellationToken);
        }

        private async ValueTask SendPublisherEndpointsDiscoveryResponseAsync(
            CancellationToken cancellationToken)
        {
            await SendDiscoveryResponseAsync(CreatePublisherEndpointsDiscoveryMessage(), cancellationToken)
                .ConfigureAwait(false);
        }

        private UadpDiscoveryResponseMessage CreatePublisherEndpointsDiscoveryMessage()
        {
            return new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId,
                DiscoveryType = UadpDiscoveryType.PublisherEndpoints,
                PublisherEndpoints = BuildPublisherEndpoints(),
                SequenceNumber = NewDiscoverySequenceNumber(),
                StatusCode = StatusCodes.Good
            };
        }

        private UadpDiscoveryResponseMessage CreateApplicationInformationDiscoveryMessage()
        {
            return new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId,
                DiscoveryType = UadpDiscoveryType.ApplicationInformation,
                ApplicationInformation = new UadpApplicationInformation
                {
                    ApplicationName = new LocalizedText(Name),
                    ApplicationUri = string.IsNullOrEmpty(Name) ? "urn:opcua:pubsub" : $"urn:opcua:pubsub:{Name}",
                    ProductUri = "urn:opcfoundation:ua-netstandard:pubsub",
                    ApplicationType = ApplicationType.ClientAndServer,
                    SupportedTransportProfiles = [TransportProfileUri]
                },
                SequenceNumber = NewDiscoverySequenceNumber(),
                StatusCode = StatusCodes.Good
            };
        }

        private async ValueTask SendPubSubConnectionDiscoveryResponseAsync(
            UadpDiscoveryProbeFilter? filter,
            CancellationToken cancellationToken)
        {
            if (!MatchesTransportProfileFilter(filter))
            {
                return;
            }
            await SendDiscoveryResponseAsync(
                CreatePubSubConnectionDiscoveryMessage(filter),
                cancellationToken).ConfigureAwait(false);
        }

        private UadpDiscoveryResponseMessage CreatePubSubConnectionDiscoveryMessage(
            UadpDiscoveryProbeFilter? filter = null)
        {
            var connection = (PubSubConnectionDataType)Configuration.Clone();
            connection.ReaderGroups = [];
            if (filter is null || !filter.IncludeWriterGroups)
            {
                connection.WriterGroups = [];
            }
            else if (!filter.IncludeDataSetWriters && !connection.WriterGroups.IsNull)
            {
                foreach (WriterGroupDataType group in connection.WriterGroups)
                {
                    group.DataSetWriters = [];
                }
            }
            return new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId,
                DiscoveryType = UadpDiscoveryType.PubSubConnection,
                Connection = connection,
                SequenceNumber = NewDiscoverySequenceNumber(),
                StatusCode = StatusCodes.Good
            };
        }

        private bool MatchesTransportProfileFilter(UadpDiscoveryProbeFilter? filter)
        {
            if (filter is null || filter.TransportProfileUris.IsNull || filter.TransportProfileUris.Count == 0)
            {
                return true;
            }
            for (int i = 0; i < filter.TransportProfileUris.Count; i++)
            {
                if (string.Equals(filter.TransportProfileUris[i], TransportProfileUri, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static DiscoveryThrottleKey CreateThrottleKey(
            UadpDiscoveryRequestMessage request)
        {
            ushort id = 0;
            if (request.ProbeFilter?.WriterGroupId is ushort writerGroupId)
            {
                id = writerGroupId;
            }
            else if (request.DataSetWriterIds.Count > 0)
            {
                id = request.DataSetWriterIds[0];
            }
            return new DiscoveryThrottleKey(request.DiscoveryType, id);
        }

        private static DiscoveryThrottleKey CreateThrottleKey(
            UadpDiscoveryResponseMessage response)
        {
            if (response.ApplicationStatus is not null)
            {
                return new DiscoveryThrottleKey(response.DiscoveryType, ushort.MaxValue);
            }
            ushort writerGroupId = response.WriterGroupId.GetValueOrDefault();
            ushort id = writerGroupId != 0
                ? writerGroupId
                : response.DataSetWriterId;

            // DataSetMetaData is one response per DataSetWriter. Keyed by the
            // WriterGroup alone, the responses of all but its first writer
            // would be suppressed as repetitions.
            ushort dataSetWriterId = response.DiscoveryType == UadpDiscoveryType.DataSetMetaData
                ? response.DataSetWriterId
                : (ushort)0;
            return new DiscoveryThrottleKey(response.DiscoveryType, id, dataSetWriterId);
        }

        private UadpDiscoveryResponseMessage CreateStatusDiscoveryMessage(PubSubState state, bool isCyclic)
        {
            var now = DateTimeUtc.From(m_timeProvider.GetUtcNow());
            return new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId,
                DiscoveryType = UadpDiscoveryType.ApplicationInformation,
                ApplicationStatus = new UadpApplicationStatus
                {
                    IsCyclic = isCyclic,
                    Status = state,
                    NextReportTime = now,
                    Timestamp = now
                },
                SequenceNumber = NewDiscoverySequenceNumber(),
                StatusCode = StatusCodes.Good
            };
        }

        private ArrayOf<EndpointDescription> BuildPublisherEndpoints()
        {
            if (Configuration.Address.TryGetValue(out NetworkAddressUrlDataType? networkAddress) &&
                !string.IsNullOrEmpty(networkAddress.Url))
            {
                return
                [
                    new EndpointDescription
                    {
                        EndpointUrl = networkAddress.Url,
                        TransportProfileUri = TransportProfileUri,
                        SecurityMode = MessageSecurityMode.None,
                        SecurityPolicyUri = SecurityPolicies.None
                    }
                ];
            }
            return [];
        }

        private ushort NewDiscoverySequenceNumber()
        {
            return unchecked((ushort)Interlocked.Increment(ref m_discoverySequenceNumber));
        }

        private static bool MatchesWriterId(ArrayOf<ushort> requested, ushort writerId)
        {
            if (requested.IsNull || requested.Count == 0)
            {
                return true;
            }
            for (int i = 0; i < requested.Count; i++)
            {
                if (requested[i] == writerId)
                {
                    return true;
                }
            }
            return false;
        }

        private async ValueTask SendNetworkMessageAsync(
            PubSubNetworkMessage networkMessage,
            CancellationToken cancellationToken)
        {
            await SendNetworkMessageAsync(networkMessage, topic: null, cancellationToken)
                .ConfigureAwait(false);
        }

        private async ValueTask SendWriterGroupNetworkMessageAsync(
            WriterGroup writerGroup,
            PubSubNetworkMessage networkMessage,
            CancellationToken cancellationToken)
        {
            string? topic = ResolveDataTopic(writerGroup, networkMessage);
            await SendNetworkMessageAsync(networkMessage, topic, writerGroup, cancellationToken)
                .ConfigureAwait(false);
        }

        private string? ResolveDataTopic(WriterGroup writerGroup, PubSubNetworkMessage networkMessage)
        {
            IPubSubTransport? transport;
            lock (m_gate)
            {
                transport = m_transport;
            }
            if (transport is not IPubSubTopicProvider provider)
            {
                return null;
            }
            ushort? dataSetWriterId = null;
            if (networkMessage.DataSetMessages.Count == 1)
            {
                dataSetWriterId = networkMessage.DataSetMessages[0].DataSetWriterId;
            }
            return provider.BuildDataTopic(PublisherId, writerGroup.Configuration, dataSetWriterId);
        }

        private ValueTask SendNetworkMessageAsync(
            PubSubNetworkMessage networkMessage,
            string? topic,
            CancellationToken cancellationToken)
        {
            return SendNetworkMessageAsync(networkMessage, topic, writerGroup: null, cancellationToken);
        }

        /// <summary>
        /// Sends a DataSetMetaData announcement through the connection's send
        /// pipeline, so a connection configured for message security secures the
        /// announcement with its SecurityMode, like its DataSetMessages, and never
        /// sends it unsecured.
        /// </summary>
        /// <param name="announcement">UADP discovery response or JSON metadata message.</param>
        /// <param name="topic">Broker topic, or <see langword="null"/> for datagram transports.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        internal ValueTask SendMetaDataAnnouncementAsync(
            PubSubNetworkMessage announcement,
            string? topic,
            CancellationToken cancellationToken)
        {
            return SendNetworkMessageAsync(announcement, topic, writerGroup: null, cancellationToken);
        }

        private async ValueTask SendNetworkMessageAsync(
            PubSubNetworkMessage networkMessage,
            string? topic,
            WriterGroup? writerGroup,
            CancellationToken cancellationToken)
        {
            IPubSubTransport? transport;
            lock (m_gate)
            {
                transport = m_transport;
            }
            if (transport is null)
            {
                return;
            }
            INetworkMessageEncoder? encoder = ResolveEncoder();
            if (encoder is null)
            {
                m_logger.NoEncoderRegistered(TransportProfileUri);
                return;
            }
            var context = new PubSubNetworkMessageContext(
                ServiceMessageContext.CreateEmpty(m_telemetry),
                m_metaDataRegistry,
                m_diagnostics,
                m_timeProvider);

            NoncePermit permit = await GetNoncePermitAsync(networkMessage, writerGroup, cancellationToken)
                .ConfigureAwait(false);
            if (!permit.CanPublish)
            {
                return;
            }
            // Check the size before the message is secured and counted: an
            // oversized batch is never sent as a whole, and it may not even be
            // encodable as one NetworkMessage.
            EncodedUadpFrame? preEncoded = null;
            int maxNetworkMessageSize = GetMaxNetworkMessageSize(writerGroup);
            if (maxNetworkMessageSize > 0 && networkMessage is UadpNetworkMessage uadp)
            {
                if (m_securityWrapper is null && RequiresInboundSecurity)
                {
                    RefuseUnsecuredMessage();
                    return;
                }
                preEncoded = await TryEncodeWithinLimitAsync(
                    uadp, encoder, context, maxNetworkMessageSize, cancellationToken).ConfigureAwait(false);
                if (preEncoded is null)
                {
                    await SendOversizedAsync(
                        transport,
                        uadp,
                        encoder,
                        context,
                        topic,
                        writerGroup,
                        maxNetworkMessageSize,
                        permit,
                        cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
            }

            ReadOnlyMemory<byte>? encoded = await EncodeOutboundAsync(
                networkMessage,
                encoder,
                context,
                permit,
                cancellationToken,
                preEncoded).ConfigureAwait(false);
            if (encoded is null)
            {
                return;
            }
            ReadOnlyMemory<byte> payload = encoded.Value;

            if (await HasCurrentFenceAsync(permit, cancellationToken).ConfigureAwait(false))
            {
                await transport.SendAsync(payload, topic, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Encodes a NetworkMessage for sending and applies the message security of
        /// the connection. Returns <see langword="null"/>, and the message must not be
        /// sent, when the connection requires message security that the message
        /// cannot carry. <paramref name="preEncoded"/> is the encoding from
        /// <see cref="TryEncodeWithinLimitAsync"/> when the size was checked before.
        /// </summary>
        private async ValueTask<ReadOnlyMemory<byte>?> EncodeOutboundAsync(
            PubSubNetworkMessage networkMessage,
            INetworkMessageEncoder encoder,
            PubSubNetworkMessageContext context,
            NoncePermit permit,
            CancellationToken cancellationToken,
            EncodedUadpFrame? preEncoded = null)
        {
            if (m_securityWrapper is not null && IsSecurableUadpMessage(networkMessage))
            {
                return await EncodeAndWrapUadpAsync(
                    networkMessage, context, permit, preEncoded, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (RequiresInboundSecurity ||
                (m_securityWrapper is not null &&
                    m_requiredSecurityMode is MessageSecurityMode.Sign
                        or MessageSecurityMode.SignAndEncrypt))
            {
                RefuseUnsecuredMessage();
                return null;
            }
            if (preEncoded is EncodedUadpFrame frame)
            {
                CountSentUadpMessage(networkMessage, context);
                return frame.Frame;
            }
            return await encoder.EncodeAsync(networkMessage, context, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Fail-closed: records that a NetworkMessage is dropped because the
        /// connection is configured for message security that cannot be applied
        /// to it. Plaintext is never emitted for a secured group.
        /// </summary>
        private void RefuseUnsecuredMessage()
        {
            m_diagnostics.Increment(PubSubDiagnosticsCounterKind.EncryptionErrors);
            m_diagnostics.RecordError(
                StatusCodes.BadSecurityModeRejected,
                "Refusing to publish an unsecured NetworkMessage on a connection " +
                "configured for message security.");
            m_logger.DroppingOutboundMessage(Name, m_requiredSecurityMode);
        }

        /// <summary>
        /// Counts a UADP NetworkMessage that was encoded before its size was
        /// checked, which does not count it.
        /// </summary>
        private static void CountSentUadpMessage(
            PubSubNetworkMessage message,
            PubSubNetworkMessageContext context)
        {
            context.Diagnostics.Increment(PubSubDiagnosticsCounterKind.SentNetworkMessages);
            if (message is UadpNetworkMessage { DataSetMessages.Count: > 0 } data)
            {
                context.Diagnostics.Increment(
                    PubSubDiagnosticsCounterKind.SentDataSetMessages,
                    data.DataSetMessages.Count);
            }
        }

        /// <summary>
        /// Returns true for the NetworkMessages that the UADP security wrapper
        /// protects: UADP data messages, and the discovery and Action requests and responses
        /// of a connection that uses the UADP encoding.
        /// </summary>
        private bool IsSecurableUadpMessage(PubSubNetworkMessage networkMessage)
        {
            if (networkMessage is UadpNetworkMessage)
            {
                return true;
            }
            return networkMessage is UadpDiscoveryRequestMessage or UadpDiscoveryResponseMessage
                or UadpActionRequestMessage or UadpActionResponseMessage &&
                TransportProfileFamily(TransportProfileUri) == "Uadp";
        }

        private ValueTask<ReadOnlyMemory<byte>> EncodeNetworkMessageAsync(
            PubSubNetworkMessage networkMessage,
            INetworkMessageEncoder encoder,
            CancellationToken cancellationToken)
        {
            var context = new PubSubNetworkMessageContext(
                ServiceMessageContext.CreateEmpty(m_telemetry),
                m_metaDataRegistry,
                m_diagnostics,
                m_timeProvider);
            return encoder.EncodeAsync(networkMessage, context, cancellationToken);
        }

        /// <summary>
        /// Returns the maximum size of the NetworkMessages sent for
        /// <paramref name="writerGroup"/>: the MaxNetworkMessageSize of the
        /// WriterGroup (Part 14 §6.2.6.4), limited by the size the connection was
        /// created with; 0 when neither sets a limit.
        /// </summary>
        private int GetMaxNetworkMessageSize(WriterGroup? writerGroup)
        {
            uint configured = writerGroup?.Configuration.MaxNetworkMessageSize ?? 0;
            int groupLimit = configured is > 0 and <= int.MaxValue ? (int)configured : 0;
            if (m_maxNetworkMessageSize <= 0)
            {
                return groupLimit;
            }
            return groupLimit > 0 ? Math.Min(groupLimit, m_maxNetworkMessageSize) : m_maxNetworkMessageSize;
        }

        /// <summary>
        /// Encodes <paramref name="message"/> without securing or counting it.
        /// Returns <see langword="null"/> when it does not fit one
        /// NetworkMessage of <paramref name="maxNetworkMessageSize"/> once it
        /// is secured, or cannot be encoded as one NetworkMessage.
        /// </summary>
        private async ValueTask<EncodedUadpFrame?> TryEncodeWithinLimitAsync(
            UadpNetworkMessage message,
            INetworkMessageEncoder encoder,
            PubSubNetworkMessageContext context,
            int maxNetworkMessageSize,
            CancellationToken cancellationToken)
        {
            bool hasPayloadHeader =
                (message.ContentMask & UadpNetworkMessageContentMask.PayloadHeader) != 0;
            if (hasPayloadHeader && message.DataSetMessages.Count > byte.MaxValue)
            {
                return null;
            }
            try
            {
                EncodedUadpFrame encoded = await EncodeUadpFrameAsync(
                    message, encoder, context, cancellationToken).ConfigureAwait(false);
                int overhead = m_securityWrapper is null ? 0 : GetSecurityOverhead(m_securityWrapper);
                return encoded.Frame.Length + overhead <= maxNetworkMessageSize ? encoded : null;
            }
            catch (Exception ex) when (message.DataSetMessages.Count > 1 &&
                ex is ServiceResultException or InvalidOperationException)
            {
                // The batch exceeds the UInt16 Sizes field or the encoder
                // buffer. The DataSetMessages are encoded one by one next,
                // which reports any other error again.
                return null;
            }
        }

        /// <summary>
        /// Encodes the cleartext of <paramref name="message"/> with the header
        /// flags it is sent with: a secured message sets the SecurityEnabled
        /// bit, which can add the ExtendedFlags1 byte.
        /// </summary>
        private async ValueTask<EncodedUadpFrame> EncodeUadpFrameAsync(
            UadpNetworkMessage message,
            INetworkMessageEncoder encoder,
            PubSubNetworkMessageContext context,
            CancellationToken cancellationToken)
        {
            if (m_securityWrapper is not null)
            {
                ReadOnlyMemory<byte> secured = UadpEncoder.EncodeWithSecurityBoundary(
                    message, context, out int securedOffset);
                return new EncodedUadpFrame(secured, securedOffset);
            }
            if (encoder is UadpEncoder)
            {
                byte[] frame = UadpEncoder.EncodeData(message, context, out int payloadOffset);
                return new EncodedUadpFrame(frame, payloadOffset);
            }
            ReadOnlyMemory<byte> encoded = await EncodeCleartextAsync(message, encoder, context, cancellationToken)
                .ConfigureAwait(false);
            return new EncodedUadpFrame(
                encoded,
                UadpDecoder.TryReadPrefix(encoded, out UadpPrefixInfo prefix) ? prefix.PrefixLength : 0);
        }

        /// <summary>
        /// Encodes <paramref name="message"/> in cleartext without counting it.
        /// An unsecured connection uses the registered encoder, because an
        /// application can register its own one, for example to supply the
        /// namespaces and structured DataTypes of its fields. As before, message
        /// security is only applied to the frames of <see cref="UadpEncoder"/>.
        /// </summary>
        private ValueTask<ReadOnlyMemory<byte>> EncodeCleartextAsync(
            UadpNetworkMessage message,
            INetworkMessageEncoder encoder,
            PubSubNetworkMessageContext context,
            CancellationToken cancellationToken)
        {
            if (m_securityWrapper is not null || encoder is UadpEncoder)
            {
                return new ValueTask<ReadOnlyMemory<byte>>(UadpEncoder.EncodeData(message, context));
            }
            // The encoder counts every message it encodes, also those that are
            // only measured or split; the sender counts what it sends instead.
            var uncounted = new PubSubNetworkMessageContext(
                context.MessageContext,
                context.MetaDataRegistry,
                new PubSubDiagnostics(PubSubDiagnosticsLevel.Low, context.TimeProvider),
                context.TimeProvider,
                context.UadpActionFieldEncoding);
            return encoder.EncodeAsync(message, uncounted, cancellationToken);
        }

        /// <summary>
        /// Sends a UADP NetworkMessage that exceeds the maximum NetworkMessage
        /// size: its DataSetMessages are filled, in their order, into
        /// successive NetworkMessages up to the size limit (Part 14
        /// §6.3.1.1.3), and only a DataSetMessage that does not fit into a
        /// NetworkMessage on its own is sent as chunk NetworkMessages
        /// (§7.2.4.4.4). Every NetworkMessage after the first one takes the
        /// next SequenceNumber and NetworkMessageNumber of the WriterGroup.
        /// </summary>
        /// <remarks>
        /// Without a PayloadHeader a subscriber identifies the DataSetMessages
        /// by their configured position (for example UADP-Periodic-Fixed), which
        /// changes when the batch is split. Such a batch is sent as chunk
        /// NetworkMessages only, because each of them carries the
        /// DataSetWriterId (Table 158).
        /// </remarks>
        private async ValueTask SendOversizedAsync(
            IPubSubTransport transport,
            UadpNetworkMessage message,
            INetworkMessageEncoder encoder,
            PubSubNetworkMessageContext context,
            string? topic,
            WriterGroup? writerGroup,
            int maxNetworkMessageSize,
            NoncePermit permit,
            CancellationToken cancellationToken)
        {
            ArrayOf<PubSubDataSetMessage> dataSetMessages = message.DataSetMessages;
            if (dataSetMessages.Count <= 1 ||
                (message.ContentMask & UadpNetworkMessageContentMask.PayloadHeader) == 0)
            {
                await SendChunkedAsync(
                    transport,
                    message,
                    encoder,
                    context,
                    topic,
                    writerGroup,
                    maxNetworkMessageSize,
                    permit,
                    cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            // Measure every DataSetMessage once, before anything is sent.
            int headerSize = 0;
            int[] sizes = new int[dataSetMessages.Count];
            for (int i = 0; i < sizes.Length; i++)
            {
                EncodedUadpFrame single = await EncodeUadpFrameAsync(
                    message with { DataSetMessages = dataSetMessages.Slice(i, 1) },
                    encoder,
                    context,
                    cancellationToken).ConfigureAwait(false);
                headerSize = single.PayloadOffset;
                sizes[i] = single.Frame.Length - single.PayloadOffset;
            }
            if (m_securityWrapper is not null)
            {
                headerSize += GetSecurityOverhead(m_securityWrapper);
            }

            ushort lastSequenceNumber = message.SequenceNumber;
            ushort lastNetworkMessageNumber = message.NetworkMessageNumber;
            int start = 0;
            while (start < sizes.Length)
            {
                // The longest run of DataSetMessages from start that fits. More
                // than one DataSetMessage adds the Sizes array (UInt16 each) and
                // a DataSetWriterId per further message to the header.
                int count = 1;
                long payloadSize = sizes[start];
                bool fits = headerSize + payloadSize <= maxNetworkMessageSize;
                while (fits &&
                    start + count < sizes.Length &&
                    count < byte.MaxValue &&
                    sizes[start] <= ushort.MaxValue &&
                    sizes[start + count] <= ushort.MaxValue &&
                    headerSize + (2 * count) + (2 * (count + 1)) + payloadSize + sizes[start + count] <=
                        maxNetworkMessageSize)
                {
                    payloadSize += sizes[start + count];
                    count++;
                }
                UadpNetworkMessage piece = message with { DataSetMessages = dataSetMessages.Slice(start, count) };
                if (start > 0)
                {
                    lastSequenceNumber = writerGroup?.ReserveNetworkSequenceNumbers(1) ??
                        unchecked((ushort)(lastSequenceNumber + 1));
                    lastNetworkMessageNumber = writerGroup?.ReserveNetworkMessageNumbers(1) ??
                        unchecked((ushort)(lastNetworkMessageNumber + 1));
                    piece = piece with
                    {
                        SequenceNumber = lastSequenceNumber,
                        NetworkMessageNumber = lastNetworkMessageNumber
                    };
                }
                start += count;

                if (!fits)
                {
                    await SendChunkedAsync(
                        transport,
                        piece,
                        encoder,
                        context,
                        topic,
                        writerGroup,
                        maxNetworkMessageSize,
                        permit,
                        cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }
                ReadOnlyMemory<byte>? encoded = await EncodeOutboundAsync(
                    piece, encoder, context, permit, cancellationToken).ConfigureAwait(false);
                if (encoded is null ||
                    !await HasCurrentFenceAsync(permit, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
                await transport.SendAsync(encoded.Value, topic, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Sends a UADP NetworkMessage that exceeds the maximum
        /// NetworkMessage size as chunk NetworkMessages (Part 14
        /// §7.2.4.4.4). Each chunk carries a piece of one DataSetMessage and
        /// is secured on its own when the connection applies message
        /// security.
        /// </summary>
        private async ValueTask SendChunkedAsync(
            IPubSubTransport transport,
            UadpNetworkMessage message,
            INetworkMessageEncoder encoder,
            PubSubNetworkMessageContext context,
            string? topic,
            WriterGroup? writerGroup,
            int maxNetworkMessageSize,
            NoncePermit permit,
            CancellationToken cancellationToken)
        {
            // One MessageSequenceNumber per DataSetMessage, for those that
            // carry no sequence number of their own.
            int reserved = Math.Max(1, message.DataSetMessages.Count);
            ushort sequenceNumber = unchecked(
                (ushort)(Interlocked.Add(ref m_chunkSequenceNumber, reserved) - reserved + 1));
            UadpSecurityWrapper? wrapper = m_securityWrapper;
            IReadOnlyList<UadpChunkFrame> chunkFrames;
            try
            {
                chunkFrames = await UadpEncoder.EncodeChunksAsync(
                    message,
                    single => EncodeCleartextAsync(single, encoder, context, cancellationToken),
                    maxNetworkMessageSize,
                    wrapper is null ? 0 : GetSecurityOverhead(wrapper),
                    securityEnabled: wrapper is not null,
                    sequenceNumber,
                    writerGroup is null ? null : writerGroup.ReserveNetworkSequenceNumbers,
                    writerGroup is null ? null : writerGroup.ReserveNetworkMessageNumbers).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_diagnostics.Increment(PubSubDiagnosticsCounterKind.ChunksDiscarded);
                m_diagnostics.RecordError(
                    StatusCodes.BadEncodingLimitsExceeded,
                    $"UADP chunking failed: {ex.Message}");
                throw;
            }
            foreach (UadpChunkFrame chunk in chunkFrames)
            {
                ReadOnlyMemory<byte> frame = chunk.Frame;
                if (wrapper is not null)
                {
                    frame = await WrapChunkAsync(wrapper, chunk, permit, cancellationToken)
                        .ConfigureAwait(false);
                }
                if (!await HasCurrentFenceAsync(permit, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
                await transport.SendAsync(frame, topic, cancellationToken)
                    .ConfigureAwait(false);
                context.Diagnostics.Increment(PubSubDiagnosticsCounterKind.SentNetworkMessages);
            }
            context.Diagnostics.Increment(
                PubSubDiagnosticsCounterKind.SentDataSetMessages,
                message.DataSetMessages.Count);
        }

        private async ValueTask<ReadOnlyMemory<byte>> WrapChunkAsync(
            UadpSecurityWrapper wrapper,
            UadpChunkFrame chunk,
            NoncePermit permit,
            CancellationToken cancellationToken)
        {
            try
            {
                return await WrapOutboundUadpAsync(
                        wrapper,
                        chunk.Frame[..chunk.PayloadOffset],
                        chunk.Frame[chunk.PayloadOffset..],
                        permit,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_diagnostics.Increment(PubSubDiagnosticsCounterKind.EncryptionErrors);
                m_diagnostics.RecordError(
                    StatusCodes.BadSecurityChecksFailed,
                    $"UADP security wrap failed: {ex.Message}");
                m_logger.UadpSecurityWrapFailed(ex);
                throw;
            }
        }

        /// <summary>
        /// Worst-case bytes the security wrapper adds to a chunk: the
        /// SecurityHeader (flags, token id, nonce length and nonce) and the
        /// signature.
        /// </summary>
        private static int GetSecurityOverhead(UadpSecurityWrapper wrapper)
        {
            return 1 + 4 + 1 + wrapper.Policy.NonceLength + wrapper.Policy.SignatureLength;
        }

        /// <summary>
        /// The security context actually used by this connection, including application overrides.
        /// </summary>
        internal PubSubSecurityContext? EffectiveSecurityContext => m_securityWrapper is null
            ? null
            : new PubSubSecurityContext(m_securityWrapper, m_securityWrapOptions);

        internal ValueTask SendTranscodedFrameAsync(
            ReadOnlyMemory<byte> frame,
            string? topic,
            CancellationToken cancellationToken)
        {
            return SendTranscodedFrameAsync(frame, topic, [], cancellationToken);
        }

        internal async ValueTask SendTranscodedFrameAsync(
            ReadOnlyMemory<byte> frame,
            string? topic,
            ArrayOf<PubSubMessageProperty> properties,
            CancellationToken cancellationToken)
        {
            await ValidateTranscodedFrameSecurityAsync(frame, cancellationToken).ConfigureAwait(false);
            await SendValidatedTranscodedFrameAsync(frame, topic, properties, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Validates raw bridge egress against the connection's effective message security.
        /// </summary>
        internal async ValueTask ValidateTranscodedFrameSecurityAsync(
            ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            MessageSecurityMode requiredMode = m_securityWrapper is null ? m_requiredSecurityMode :
                m_securityWrapOptions == UadpSecurityWrapOptions.SignAndEncrypt
                    ? MessageSecurityMode.SignAndEncrypt
                    : MessageSecurityMode.Sign;
            if (requiredMode is MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt)
            {
                if (!UadpDecoder.TryReadPrefix(frame, out UadpPrefixInfo prefix) ||
                    !prefix.SecurityEnabled ||
                    !UadpSecurityHeader.TryRead(frame.Span[prefix.PrefixLength..], out UadpSecurityHeader header,
                        out _) ||
                    (header.SecurityFlags & (byte)UadpSecurityFlagsEncodingMask.NetworkMessageSigned) == 0 ||
                    (requiredMode == MessageSecurityMode.SignAndEncrypt &&
                        (header.SecurityFlags & (byte)UadpSecurityFlagsEncodingMask.NetworkMessageEncrypted) == 0) ||
                    m_securityWrapper is null ||
                    !await m_securityWrapper.VerifyOutboundAsync(frame, prefix.PrefixLength, cancellationToken)
                        .ConfigureAwait(false))
                {
                    throw new ServiceResultException(StatusCodes.BadSecurityModeInsufficient);
                }
            }
        }

        /// <summary>
        /// Sends a frame after the complete transcode result has passed security preflight.
        /// </summary>
        internal async ValueTask SendValidatedTranscodedFrameAsync(
            ReadOnlyMemory<byte> frame,
            string? topic,
            ArrayOf<PubSubMessageProperty> properties,
            CancellationToken cancellationToken)
        {
            IPubSubTransport? transport;
            lock (m_gate)
            {
                transport = m_transport;
            }
            if (transport is null)
            {
                m_logger.NoTransportOpen(Name);
                return;
            }
            if (m_maxNetworkMessageSize > 0 && frame.Length > m_maxNetworkMessageSize)
            {
                // Only unsecured DataSetMessage NetworkMessages can be split
                // into chunk NetworkMessages here; a secured frame would have
                // to be secured per chunk, which needs the original payload.
                IReadOnlyList<UadpChunkFrame>? chunks = UadpChunker.TrySplitNetworkMessage(
                    frame,
                    m_maxNetworkMessageSize,
                    securityOverhead: 0,
                    securityEnabled: false,
                    unchecked((ushort)Interlocked.Increment(ref m_chunkSequenceNumber)));
                if (chunks is not null)
                {
                    foreach (UadpChunkFrame chunk in chunks)
                    {
                        await transport.SendAsync(chunk.Frame, topic: null, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    return;
                }
            }
            if (properties.Count > 0 && transport is IPubSubHeaderTransport headerTransport)
            {
                await headerTransport
                    .SendAsync(frame, topic, properties, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            await transport.SendAsync(frame, topic, cancellationToken)
                .ConfigureAwait(false);
        }

        private async ValueTask<ReadOnlyMemory<byte>> EncodeAndWrapUadpAsync(
            PubSubNetworkMessage message,
            PubSubNetworkMessageContext context,
            NoncePermit permit,
            EncodedUadpFrame? preEncoded,
            CancellationToken cancellationToken)
        {
            ReadOnlyMemory<byte> wrapped;
            try
            {
                int payloadOffset = preEncoded?.PayloadOffset ?? 0;
                ReadOnlyMemory<byte> encoded = preEncoded?.Frame ??
                    UadpEncoder.EncodeWithSecurityBoundary(
                        message, context, out payloadOffset);
                ReadOnlyMemory<byte> prefix = encoded[..payloadOffset];
                ReadOnlyMemory<byte> inner = encoded[payloadOffset..];
                wrapped = await WrapOutboundUadpAsync(m_securityWrapper!, prefix, inner, permit, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_diagnostics.Increment(PubSubDiagnosticsCounterKind.EncryptionErrors);
                m_diagnostics.RecordError(
                    StatusCodes.BadSecurityChecksFailed,
                    $"UADP security wrap failed: {ex.Message}");
                m_logger.UadpSecurityWrapFailed(ex);
                throw;
            }

            // The encoder counts the messages it encodes; the secured encoding bypasses
            // it, so count the secured message in the same way.
            CountSentUadpMessage(message, context);
            return wrapped;
        }

        private async ValueTask<NoncePermit> GetNoncePermitAsync(
            PubSubNetworkMessage message, WriterGroup? writerGroup, CancellationToken cancellationToken)
        {
            if (m_nonceSequences is null || !IsSecurableUadpMessage(message))
            {
                return default;
            }
            string componentId = writerGroup is null
                ? $"pubsub:control:{Name}"
                : BuildWriterGroupComponentId(Name, writerGroup.Name);
            long fence = await m_nonceSequences.GetActiveFenceAsync(componentId, cancellationToken)
                .ConfigureAwait(false);
            return new NoncePermit(componentId, fence);
        }

        private async ValueTask<bool> HasCurrentFenceAsync(NoncePermit permit, CancellationToken cancellationToken)
        {
            return permit.ComponentId is null ||
                await m_nonceSequences!.GetActiveFenceAsync(permit.ComponentId, cancellationToken)
                    .ConfigureAwait(false) == permit.Fence;
        }

        private ValueTask<ReadOnlyMemory<byte>> WrapOutboundUadpAsync(
            UadpSecurityWrapper wrapper,
            ReadOnlyMemory<byte> prefix,
            ReadOnlyMemory<byte> inner,
            NoncePermit permit,
            CancellationToken cancellationToken)
        {
            if (permit.ComponentId is not string componentId)
            {
                return wrapper.WrapAsync(prefix, inner, m_securityWrapOptions, cancellationToken);
            }
            // Use the subscriber's wire identity; configured ids can be absent from the header.
            if (!UadpDecoder.TryReadPrefix(prefix, out UadpPrefixInfo wire))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "Cannot identify the outbound PubSub replay scope.");
            }
            return wrapper.WrapWithNonceSequenceAsync(prefix, inner, m_securityWrapOptions,
                (tokenId, ct) => m_nonceSequences!.NextAsync(
                    wire.PublisherId, wire.WriterGroupId, tokenId, componentId, permit.Fence, ct),
                cancellationToken);
        }

        /// <summary>
        /// An encoded UADP NetworkMessage in cleartext and the offset at which
        /// the security wrapper inserts the SecurityHeader.
        /// </summary>
        private readonly record struct EncodedUadpFrame(ReadOnlyMemory<byte> Frame, int PayloadOffset);

        private readonly record struct NoncePermit(string? ComponentId, long Fence)
        {
            /// <summary>
            /// Whether this send has a current fence or does not require one.
            /// </summary>
            public bool CanPublish => ComponentId is null || Fence > 0;
        }

        private INetworkMessageEncoder? ResolveEncoder()
        {
            if (m_encoders.TryGetValue(TransportProfileUri, out INetworkMessageEncoder? exact))
            {
                return exact;
            }
            // Fallback: pick by encoding family.
            string family = TransportProfileFamily(TransportProfileUri);
            foreach (KeyValuePair<string, INetworkMessageEncoder> entry in m_encoders)
            {
                if (TransportProfileFamily(entry.Key) == family)
                {
                    return entry.Value;
                }
            }
            return null;
        }

        private INetworkMessageDecoder? ResolveDecoder()
        {
            if (m_decoders.TryGetValue(TransportProfileUri, out INetworkMessageDecoder? exact))
            {
                return exact;
            }
            string family = TransportProfileFamily(TransportProfileUri);
            foreach (KeyValuePair<string, INetworkMessageDecoder> entry in m_decoders)
            {
                if (TransportProfileFamily(entry.Key) == family)
                {
                    return entry.Value;
                }
            }
            return null;
        }

        private string ResolveEncoderProfile()
        {
            // Map a transport profile to the encoding family used to
            // populate the WriterGroup's PubSubNetworkMessage subtype.
            return TransportProfileFamily(TransportProfileUri) switch
            {
                "Json" => Profiles.PubSubMqttJsonTransport,
                _ => Profiles.PubSubUdpUadpTransport
            };
        }

        private static string TransportProfileFamily(string profile)
        {
            return profile?.IndexOf("Json", StringComparison.OrdinalIgnoreCase) >= 0
                ? "Json"
                : "Uadp";
        }

        /// <summary>
        /// Feeds a (verified and decrypted) chunk NetworkMessage into the
        /// reassembler and, once the payload is complete, returns the
        /// cleartext NetworkMessage rebuilt from the chunk header and the
        /// reassembled DataSetMessage (Part 14 §7.2.4.4.4).
        /// </summary>
        private ReadOnlyMemory<byte>? TryReassembleChunk(
            ReadOnlyMemory<byte> frame,
            in UadpPrefixInfo prefix)
        {
            m_diagnostics.Increment(PubSubDiagnosticsCounterKind.ChunksReceived);
            ReadOnlyMemory<byte> inner = frame[prefix.PrefixLength..];
            if (!UadpChunker.TryParseChunk(inner,
                out _, out _, out _, out _))
            {
                m_diagnostics.Increment(PubSubDiagnosticsCounterKind.ChunksDiscarded);
                m_diagnostics.RecordError(
                    StatusCodes.BadDecodingError,
                    "Inbound UADP chunk frame header malformed.");
                return null;
            }
            int pendingBefore = m_reassembler.PendingCount;
            if (!m_reassembler.TryAddChunk(
                prefix.PublisherId, prefix.WriterGroupId, prefix.ChunkDataSetWriterId, inner,
                out ReadOnlyMemory<byte>? reassembled) ||
                reassembled is null)
            {
                int pendingAfter = m_reassembler.PendingCount;
                if (pendingAfter < pendingBefore)
                {
                    m_diagnostics.Increment(
                        PubSubDiagnosticsCounterKind.ChunkTimeouts);
                }
                return null;
            }
            m_diagnostics.Increment(PubSubDiagnosticsCounterKind.ChunksReassembled);
            return UadpChunker.ComposeReassembledNetworkMessage(
                frame.Span, prefix, reassembled.Value.Span);
        }

        private async ValueTask<(ReadOnlyMemory<byte> Payload, bool SignatureVerified)?> TryUnwrapInboundAsync(
            ReadOnlyMemory<byte> frame,
            int prefixLength,
            PublisherId publisherId,
            ushort writerGroupId,
            MessageSecurityMode requiredMode,
            CancellationToken cancellationToken)
        {
            try
            {
                ReadOnlyMemory<byte> prefix = frame[..prefixLength];
                ReadOnlyMemory<byte> securityAndPayload = frame[prefixLength..];

                UadpSecurityWrapper.UnwrapResult result = await m_securityWrapper!
                    .TryUnwrapAsync(
                        prefix,
                        securityAndPayload,
                        publisherId,
                        writerGroupId,
                        requiredMode,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!result.IsSuccess || result.InnerPayload is null)
                {
                    RecordSecurityFailure(result.Status, result.Reason ?? "Unwrap failed");
                    return null;
                }

                ReadOnlyMemory<byte> cleartext = result.InnerPayload.Value;
                int totalLength = prefix.Length + cleartext.Length;
                byte[] combined = new byte[totalLength];
                prefix.Span.CopyTo(combined);
                cleartext.Span.CopyTo(combined.AsSpan(prefix.Length));
                return (combined, result.SignatureVerified);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordSecurityFailure(StatusCodes.BadSecurityChecksFailed, ex.Message);
                m_logger.UadpUnwrapThrewOnInboundFrame(ex);
                return null;
            }
        }

        private void RecordSecurityFailure(StatusCode status, string message)
        {
            PubSubDiagnosticsCounterKind kind;
            uint statusCode = status.Code;
            if (statusCode == StatusCodes.BadSecurityChecksFailed)
            {
                kind = PubSubDiagnosticsCounterKind.SignatureErrors;
            }
            else if (statusCode == StatusCodes.BadDecodingError)
            {
                kind = PubSubDiagnosticsCounterKind.EncryptionErrors;
            }
            else
            {
                kind = PubSubDiagnosticsCounterKind.SecurityTokenErrors;
            }
            m_diagnostics.Increment(kind);
            if (message.Contains("Replay", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("nonce", StringComparison.OrdinalIgnoreCase))
            {
                m_diagnostics.Increment(PubSubDiagnosticsCounterKind.ReplayErrors);
            }
            m_diagnostics.RecordError(status, message);
        }

        private sealed class ReceivedSinkRegistration : IDisposable
        {
            private readonly IReceivedNetworkMessageSink m_sink;
            private PubSubConnection? m_owner;

            public ReceivedSinkRegistration(
                PubSubConnection owner,
                IReceivedNetworkMessageSink sink)
            {
                m_owner = owner;
                m_sink = sink;
            }

            public void Dispose()
            {
                PubSubConnection? owner = Interlocked.Exchange(ref m_owner, null);
                owner?.RemoveReceivedSink(m_sink);
            }
        }

        private readonly record struct InboundMetaDataIdentity(
            PublisherId PublisherId,
            ushort WriterGroupId,
            ushort DataSetWriterId);

        private readonly record struct DiscoveryThrottleKey(
            UadpDiscoveryType DiscoveryType,
            ushort Id,
            ushort DataSetWriterId = 0);

        private sealed class PubSubDiscoveryCollector : IDisposable
        {
            private readonly PubSubDiscoveryRequest m_request;
            private readonly List<UadpDiscoveryResponseMessage> m_responses = [];
            private readonly SemaphoreSlim m_signal = new(0, int.MaxValue);
            private readonly Lock m_gate = new();
            private int m_disposed;

            public PubSubDiscoveryCollector(PubSubDiscoveryRequest request)
            {
                m_request = request;
            }

            public bool TryAdd(UadpDiscoveryResponseMessage response)
            {
                if (response.DiscoveryType != m_request.DiscoveryType)
                {
                    return false;
                }
                if (!MatchesResponseWriterIds(response))
                {
                    return false;
                }
                lock (m_gate)
                {
                    if (Volatile.Read(ref m_disposed) != 0)
                    {
                        return false;
                    }
                    m_responses.Add(response);
                    m_signal.Release();
                }
                return true;
            }

            public async ValueTask<PubSubDiscoveryResult> CollectAsync(
                TimeSpan timeout,
                CancellationToken cancellationToken)
            {
                var stopwatch = Stopwatch.StartNew();
                while (stopwatch.Elapsed < timeout)
                {
                    TimeSpan remaining = timeout - stopwatch.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }
                    _ = await m_signal.WaitAsync(remaining, cancellationToken)
                        .ConfigureAwait(false);
                }
                return ToResult();
            }

            public void Dispose()
            {
                _ = Interlocked.Exchange(ref m_disposed, 1);
                m_signal.Dispose();
            }

            private PubSubDiscoveryResult ToResult()
            {
                UadpDiscoveryResponseMessage[] responses;
                lock (m_gate)
                {
                    responses = [.. m_responses];
                }

                var metaData = new List<PubSubDataSetMetaDataDiscoveryResult>();
                var writerConfigurations =
                    new List<PubSubDataSetWriterConfigurationDiscoveryResult>();
                var endpoints = new List<EndpointDescription>();
                for (int i = 0; i < responses.Length; i++)
                {
                    UadpDiscoveryResponseMessage response = responses[i];
                    switch (response.DiscoveryType)
                    {
                        case UadpDiscoveryType.DataSetMetaData:
                            metaData.Add(new PubSubDataSetMetaDataDiscoveryResult
                            {
                                PublisherId = response.PublisherId,
                                WriterGroupId = response.WriterGroupId ?? 0,
                                DataSetWriterId = response.DataSetWriterId,
                                StatusCode = response.StatusCode,
                                DataSetMetaData = response.DataSetMetaData
                            });
                            break;
                        case UadpDiscoveryType.DataSetWriterConfiguration:
                            writerConfigurations.Add(
                                new PubSubDataSetWriterConfigurationDiscoveryResult
                                {
                                    PublisherId = response.PublisherId,
                                    WriterGroupId = response.WriterGroupId ?? 0,
                                    DataSetWriterIds = response.DataSetWriterIds,
                                    StatusCode = response.StatusCode,
                                    WriterConfiguration = response.WriterConfiguration
                                });
                            break;
                        case UadpDiscoveryType.PublisherEndpoints:
                            endpoints.AddRange(response.PublisherEndpoints);
                            break;
                    }
                }
                return new PubSubDiscoveryResult
                {
                    DataSetMetaDataEntries = [.. metaData],
                    WriterConfigurations = [.. writerConfigurations],
                    PublisherEndpoints = [.. endpoints]
                };
            }

            private bool MatchesResponseWriterIds(UadpDiscoveryResponseMessage response)
            {
                if (m_request.DataSetWriterIds.IsNull || m_request.DataSetWriterIds.Count == 0)
                {
                    return true;
                }
                if (response.DiscoveryType == UadpDiscoveryType.DataSetMetaData)
                {
                    return MatchesWriterId(m_request.DataSetWriterIds, response.DataSetWriterId);
                }
                if (response.DiscoveryType == UadpDiscoveryType.DataSetWriterConfiguration)
                {
                    for (int i = 0; i < response.DataSetWriterIds.Count; i++)
                    {
                        if (MatchesWriterId(m_request.DataSetWriterIds, response.DataSetWriterIds[i]))
                        {
                            return true;
                        }
                    }
                    return false;
                }
                return true;
            }
        }

        private readonly struct ActionCorrelationKey : IEquatable<ActionCorrelationKey>
        {
            private readonly ushort m_requestId;
            private readonly string m_correlationData;

            public ActionCorrelationKey(ushort requestId, ByteString correlationData)
            {
                m_requestId = requestId;
                m_correlationData = ToCorrelationKey(correlationData);
            }

            public bool Equals(ActionCorrelationKey other)
            {
                return m_requestId == other.m_requestId &&
                    string.Equals(m_correlationData, other.m_correlationData, StringComparison.Ordinal);
            }

            public override bool Equals(object? obj)
            {
                return obj is ActionCorrelationKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (m_requestId * 397) ^ StringComparer.Ordinal.GetHashCode(m_correlationData);
                }
            }

            private static string ToCorrelationKey(ByteString value)
            {
                if (value.IsNull || value.Span.Length == 0)
                {
                    return string.Empty;
                }
                return Convert.ToBase64String(value.Span.ToArray());
            }
        }

        private sealed record ActionResponder(
            IPubSubActionHandler Handler,
            bool AllowUnsecured,
            PubSubResponseAddressPolicy ResponseAddressPolicy);

        private readonly struct ActionHandlerKey : IEquatable<ActionHandlerKey>
        {
            private readonly ushort m_dataSetWriterId;
            private readonly ushort m_actionTargetId;
            private readonly string m_actionName;

            public ActionHandlerKey(
                ushort dataSetWriterId,
                ushort actionTargetId,
                string actionName)
            {
                m_dataSetWriterId = dataSetWriterId;
                m_actionTargetId = actionTargetId;
                m_actionName = actionName ?? string.Empty;
            }

            public bool Equals(ActionHandlerKey other)
            {
                return m_dataSetWriterId == other.m_dataSetWriterId &&
                    m_actionTargetId == other.m_actionTargetId &&
                    string.Equals(m_actionName, other.m_actionName, StringComparison.Ordinal);
            }

            public override bool Equals(object? obj)
            {
                return obj is ActionHandlerKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = m_dataSetWriterId;
                    hash = (hash * 397) ^ m_actionTargetId;
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(m_actionName);
                    return hash;
                }
            }
        }

        private sealed class PendingActionRequest : IDisposable
        {
            private readonly SemaphoreSlim m_signal = new(0, 1);
            private readonly Lock m_gate = new();
            private PubSubActionResponse? m_response;
            private int m_disposed;

            public PendingActionRequest(
                ushort requestId,
                ByteString correlationData,
                PubSubActionTarget target)
            {
                Key = new ActionCorrelationKey(requestId, correlationData);
                Target = target;
            }

            public ActionCorrelationKey Key { get; }

            public PubSubActionTarget Target { get; }

            public bool TryComplete(PubSubActionResponse response)
            {
                lock (m_gate)
                {
                    if (Volatile.Read(ref m_disposed) != 0 || m_response is not null)
                    {
                        return false;
                    }
                    m_response = response with { Target = response.Target with { ConnectionName = Target.ConnectionName } };
                    m_signal.Release();
                    return true;
                }
            }

            public async ValueTask<PubSubActionResponse> WaitAsync(
                TimeSpan timeout,
                CancellationToken cancellationToken)
            {
                bool signaled = await m_signal.WaitAsync(timeout, cancellationToken)
                    .ConfigureAwait(false);
                if (!signaled)
                {
                    throw new TimeoutException("The PubSub Action response was not received before the timeout.");
                }
                lock (m_gate)
                {
                    return m_response!;
                }
            }

            public void Dispose()
            {
                _ = Interlocked.Exchange(ref m_disposed, 1);
                m_signal.Dispose();
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            try
            {
                await DisableAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
            m_reassembler.Dispose();
            m_nonceSequences?.Dispose();
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="PubSubConnection"/>.
    /// </summary>
    internal static partial class PubSubConnectionLog
    {
        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 0, Level = LogLevel.Error,
            Message = "Failed to create transport for {Conn}.")]
        public static partial void FailedToCreateTransport(this ILogger logger, Exception exception, string conn);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 1, Level = LogLevel.Error,
            Message = "Transport close failed.")]
        public static partial void TransportCloseFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 2, Level = LogLevel.Error,
            Message = "Received-message sink threw on connection '{Connection}'.")]
        public static partial void ReceivedMessageSinkThrew(
            this ILogger logger,
            Exception exception,
            string connection);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 3, Level = LogLevel.Warning,
            Message = "No decoder registered for {Profile}; receive disabled.")]
        public static partial void NoDecoderRegistered(this ILogger logger, string profile);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 4, Level = LogLevel.Warning,
            Message = "Inbound UADP chunk reassembly threw; dropping frame.")]
        public static partial void InboundUadpChunkReassemblyThrew(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 6, Level = LogLevel.Warning,
            Message = "Dropping unsecured inbound frame on connection '{Connection}' requiring {Mode}.")]
        public static partial void DroppingUnsecuredInboundFrame(
            this ILogger logger,
            string connection,
            MessageSecurityMode mode);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 7, Level = LogLevel.Debug,
            Message = "Dropping non-UADP inbound frame on connection '{Connection}' requiring {Mode}.")]
        public static partial void DroppingNonUadpInboundFrame(
            this ILogger logger,
            string connection,
            MessageSecurityMode mode);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 8, Level = LogLevel.Error,
            Message = "Decoder threw on inbound frame.")]
        public static partial void DecoderThrewOnInboundFrame(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 9, Level = LogLevel.Error,
            Message = "Reader group {Group} dispatch threw.")]
        public static partial void ReaderGroupDispatchThrew(
            this ILogger logger,
            Exception exception,
            string group);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 10, Level = LogLevel.Error,
            Message = "Receive loop terminated.")]
        public static partial void ReceiveLoopTerminated(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 26, Level = LogLevel.Warning,
            Message = "Processing an inbound frame on connection {Connection} failed; the frame was dropped.")]
        public static partial void InboundFrameProcessingThrew(
            this ILogger logger,
            Exception exception,
            string connection);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 11, Level = LogLevel.Warning,
            Message = "Discarding stale inbound metadata for writer {WriterId}: incoming major {Incoming} < " +
                "registered major {Existing}.")]
        public static partial void DiscardingStaleInboundMetadata(
            this ILogger logger,
            ushort writerId,
            uint incoming,
            uint existing);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 12, Level = LogLevel.Debug,
            Message = "Registered inbound metadata for writer {WriterId} (major {Major}).")]
        public static partial void RegisteredInboundMetadata(this ILogger logger, ushort writerId, uint major);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 21, Level = LogLevel.Debug,
            Message = "Ignoring inbound metadata for writer {WriterId}: no configured DataSetReader " +
                "expects it or the connection's metadata identity budget is exhausted.")]
        public static partial void IgnoringUnexpectedInboundMetadata(this ILogger logger, ushort writerId);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 24, Level = LogLevel.Information,
            Message = "Connection {Connection} requested the DataSetMetaData of {Count} DataSetWriters " +
                "whose metadata had been evicted while they were idle.")]
        public static partial void RequestedEvictedMetadata(this ILogger logger, string connection, int count);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 25, Level = LogLevel.Debug,
            Message = "Connection {Connection} could not request evicted DataSetMetaData.")]
        public static partial void EvictedMetadataRequestFailed(
            this ILogger logger,
            Exception exception,
            string connection);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 13, Level = LogLevel.Error,
            Message = "Inbound metadata registration failed for writer {WriterId}.")]
        public static partial void InboundMetadataRegistrationFailed(
            this ILogger logger,
            Exception exception,
            ushort writerId);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 14, Level = LogLevel.Error,
            Message = "Action handler for writer {WriterId}, target {TargetId} threw.")]
        public static partial void ActionHandlerThrew(
            this ILogger logger,
            Exception exception,
            ushort writerId,
            ushort targetId);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 15, Level = LogLevel.Warning,
            Message = "No encoder registered for {Profile}; publish skipped.")]
        public static partial void NoEncoderRegistered(this ILogger logger, string profile);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 16, Level = LogLevel.Error,
            Message = "Dropping outbound message on connection '{Connection}': configured SecurityMode {Mode} " +
                "cannot be applied to this message.")]
        public static partial void DroppingOutboundMessage(
            this ILogger logger,
            string connection,
            MessageSecurityMode mode);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 17, Level = LogLevel.Warning,
            Message = "No transport open on connection '{Connection}'; transcoded frame dropped.")]
        public static partial void NoTransportOpen(this ILogger logger, string connection);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 18, Level = LogLevel.Error,
            Message = "UADP security wrap failed; dropping message.")]
        public static partial void UadpSecurityWrapFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 20, Level = LogLevel.Error,
            Message = "UADP unwrap threw on inbound frame.")]
        public static partial void UadpUnwrapThrewOnInboundFrame(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 22, Level = LogLevel.Warning,
            Message = "Could not send the {DiscoveryType} discovery message on connection '{Connection}'.")]
        public static partial void DiscoveryMessageNotSent(
            this ILogger logger,
            Exception exception,
            UadpDiscoveryType discoveryType,
            string connection);

        [LoggerMessage(EventId = PubSubEventIds.PubSubConnection + 23, Level = LogLevel.Warning,
            Message = "Could not send the Action response of DataSetWriter {WriterId} on connection '{Connection}'. " +
                "{Dropped} Action responses were dropped so far.")]
        public static partial void ActionResponseNotSent(
            this ILogger logger,
            Exception exception,
            ushort writerId,
            string connection,
            long dropped);
    }
}
