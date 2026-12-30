// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;

namespace Opc.Ua
{
    /// <summary>
    /// Stores context information associated with a session is used during message processing.
    /// </summary>
    public class ServiceMessageContext : IServiceMessageContext
    {
        /// <summary>
        /// Initializes the object with default values and a encodeable factory.
        /// </summary>
        /// <param name="telemetry">The telemetry context to use to create
        /// observability instruments.</param>
        /// <param name="factory">The private encodeable factory to use.</param>
        public ServiceMessageContext(ITelemetryContext telemetry, IEncodeableFactory factory)
            : this(telemetry, factory, new NamespaceTable(), new StringTable())
        {
        }

        /// <summary>
        /// Create a copy of the provided context
        /// </summary>
        /// <param name="context"></param>
        /// <param name="telemetry">The telemetry context to use to create
        /// obvservability instruments</param>
        public ServiceMessageContext(IServiceMessageContext context, ITelemetryContext telemetry)
            : this(context, telemetry, shareMappings: false)
        {
        }

        /// <summary>
        /// Creates a per-message context over existing mappings without first allocating empty tables.
        /// </summary>
        internal ServiceMessageContext(ITelemetryContext telemetry, IEncodeableFactory factory,
            NamespaceTable namespaceUris, StringTable serverUris)
        {
            m_mapping = new MappingSnapshot(namespaceUris, serverUris, 0);
            Telemetry = telemetry;
            Factory = factory;
            MaxStringLength = DefaultEncodingLimits.MaxStringLength;
            MaxByteStringLength = DefaultEncodingLimits.MaxByteStringLength;
            MaxArrayLength = DefaultEncodingLimits.MaxArrayLength;
            MaxMessageSize = DefaultEncodingLimits.MaxMessageSize;
            MaxEncodingNestingLevels = DefaultEncodingLimits.MaxEncodingNestingLevels;
            MaxDecoderRecoveries = DefaultEncodingLimits.MaxDecoderRecoveries;
        }

        /// <summary>
        /// Copies decoder settings, optionally sharing the owner's live URI tables for internal clients.
        /// </summary>
        internal ServiceMessageContext(IServiceMessageContext context, ITelemetryContext telemetry, bool shareMappings)
            : this(context.Telemetry ?? telemetry, context.Factory,
                shareMappings ? context.NamespaceUris : new NamespaceTable(context.NamespaceUris),
                shareMappings ? context.ServerUris : new StringTable(context.ServerUris))
        {
            MaxStringLength = context.MaxStringLength;
            MaxByteStringLength = context.MaxByteStringLength;
            MaxArrayLength = context.MaxArrayLength;
            MaxMessageSize = context.MaxMessageSize;
            MaxEncodingNestingLevels = context.MaxEncodingNestingLevels;
            MaxDecoderRecoveries = context.MaxDecoderRecoveries;
            DeferNotificationBodies = context is ServiceMessageContext { DeferNotificationBodies: true };
            RecycleNotificationBodies = context is ServiceMessageContext { RecycleNotificationBodies: true };
            ExtensionObjectCapturePolicy = (context as ServiceMessageContext)?.ExtensionObjectCapturePolicy;
            BatchBinaryCaptures = context is ServiceMessageContext { BatchBinaryCaptures: true };
            JsonEncodingProfile = (context as ServiceMessageContext)?.JsonEncodingProfile;
        }

        /// <summary>
        /// Creates a new context with default values and an empty encodeable factory.
        /// </summary>
        /// <param name="telemetry">The telemetry context to use to create
        /// observability instruments.</param>
        /// <returns>A new instance of <see cref="ServiceMessageContext"/>.</returns>
        public static ServiceMessageContext CreateEmpty(ITelemetryContext telemetry)
        {
            return new ServiceMessageContext(telemetry, new EncodeableFactory());
        }

        /// <inheritdoc/>
        public ITelemetryContext Telemetry { get; }

        /// <inheritdoc/>
        public int MaxStringLength { get; set; }

        /// <inheritdoc/>
        public int MaxArrayLength { get; set; }

        /// <inheritdoc/>
        public int MaxByteStringLength { get; set; }

        /// <inheritdoc/>
        public int MaxMessageSize { get; set; }

        /// <inheritdoc/>
        public int MaxEncodingNestingLevels { get; set; }

        /// <inheritdoc/>
        public int MaxDecoderRecoveries { get; set; }

        /// <summary>
        /// Keep the bodies of DataChangeNotification and EventNotificationList as
        /// bytes while decoding, and decode each on first use. A body that turns out
        /// to be malformed then does not fail the response it arrived in: reading it
        /// finds no value, and the failure is logged.
        /// </summary>
        public bool DeferNotificationBodies { get; set; }

        /// <summary>
        /// Rent the arrays of structures of a deferred notification body, such as
        /// its monitored item notifications, from a pool when the body is decoded.
        /// A consumer that releases the body with recycle, after its handlers
        /// returned, gives them back; otherwise the garbage collector takes them.
        /// Only useful with <see cref="DeferNotificationBodies"/> and a consumer that
        /// recycles, such as the client subscription manager with pooled
        /// notifications.
        /// </summary>
        public bool RecycleNotificationBodies { get; set; }

        /// <inheritdoc/>
        /// <remarks>
        /// Read without a lock: every encoder and decoder of a server reads it, from
        /// all request threads at once, and a lock around a reference read became a
        /// waiting point once responses were encoded concurrently. The tables and
        /// <see cref="MappingVersion"/> are published together, as one immutable
        /// snapshot, so a reader that sees the version unchanged around reading a
        /// table read the table of that version. Setters serialise on a lock.
        /// </remarks>
        public NamespaceTable NamespaceUris
        {
            get => Volatile.Read(ref m_mapping).NamespaceUris;
            set
            {
                lock (m_mappingGate)
                {
                    value ??= new NamespaceTable();
                    MappingSnapshot current = m_mapping;
                    if (!ReferenceEquals(current.NamespaceUris, value))
                    {
                        Volatile.Write(
                            ref m_mapping,
                            new MappingSnapshot(value, current.ServerUris, current.Version + 1));
                    }
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>Read without a lock; see <see cref="NamespaceUris"/>.</remarks>
        public StringTable ServerUris
        {
            get => Volatile.Read(ref m_mapping).ServerUris;
            set
            {
                lock (m_mappingGate)
                {
                    value ??= new StringTable();
                    MappingSnapshot current = m_mapping;
                    if (!ReferenceEquals(current.ServerUris, value))
                    {
                        Volatile.Write(
                            ref m_mapping,
                            new MappingSnapshot(current.NamespaceUris, value, current.Version + 1));
                    }
                }
            }
        }

        /// <inheritdoc/>
        public IEncodeableFactory Factory
        {
            get;
            private set
            {
                if (value == null)
                {
                    field = EncodeableFactory.Root.IsValueCreated ?
                        EncodeableFactory.Root.Value :
                        new EncodeableFactory();
                    return;
                }

                field = value;
            }
        }

        /// <summary>
        /// The policy for application bodies of this message, never a session or an ambient default.
        /// </summary>
        internal IExtensionObjectCapturePolicy? ExtensionObjectCapturePolicy { get; set; }

        /// <summary>
        /// Allows short-lived binary read results to share owned storage during materialized delivery.
        /// </summary>
        internal bool BatchBinaryCaptures { get; init; }

        /// <summary>
        /// Gets the negotiated JSON wire shape for channels supporting multiple profiles.
        /// </summary>
        internal JsonEncoderOptions? JsonEncodingProfile { get; init; }

        /// <summary>
        /// Whether typed-only fields are being read as part of an explicit conversion.
        /// </summary>
        internal bool IsRetainedDecode { get; init; }

        /// <summary>
        /// Records nested opaque fields on the private context of one retained-body decode.
        /// </summary>
        internal int CapturedNestedBodies { get; set; }

        /// <summary>
        /// Shares the body limit across typed inline decoding and the subsequent visitor pass.
        /// </summary>
        internal CapturedBodyBudget? CaptureBudget { get; init; }

        /// <summary>
        /// Gets the monotonic version of the namespace/server table holders.
        /// </summary>
        internal long MappingVersion => Volatile.Read(ref m_mapping).Version;

        /// <summary>
        /// Copies a pristine retained-body context. The immutable table snapshot and its update
        /// gate can be shared. Each codec gets private limits, table setters and nested-body counters.
        /// </summary>
        internal ServiceMessageContext CopyForReplay()
        {
            return (ServiceMessageContext)MemberwiseClone();
        }

        /// <summary>
        /// The namespace and server tables with the version they were published at.
        /// </summary>
        private sealed class MappingSnapshot
        {
            public MappingSnapshot(NamespaceTable namespaceUris, StringTable serverUris, long version)
            {
                NamespaceUris = namespaceUris;
                ServerUris = serverUris;
                Version = version;
            }

            public NamespaceTable NamespaceUris { get; }

            public StringTable ServerUris { get; }

            public long Version { get; }
        }

        private readonly Lock m_mappingGate = new();
        private MappingSnapshot m_mapping;
    }
}
