// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Opc.Ua.Bindings;

namespace Opc.Ua
{
    /// <summary>
    /// Stores the configuration settings for a channel.
    /// </summary>
    public class TransportListenerSettings
    {
        /// <summary>
        /// Gets or sets the descriptions for the endpoints supported by the listener.
        /// </summary>
        public List<EndpointDescription>? Descriptions { get; set; }

        /// <summary>
        /// Gets or sets the configuration for the endpoints.
        /// </summary>
        public EndpointConfiguration? Configuration { get; set; }

        /// <summary>
        /// Gets or sets the registry that exposes the server's instance
        /// certificates and chain blobs.
        /// </summary>
        public ICertificateRegistry? ServerCertificates { get; set; }

        /// <summary>
        /// Gets or Sets the certificate validator.
        /// </summary>
        /// <remarks>
        /// This is the object used by the channel to validate received certificates.
        /// Validatation errors are reported to the application via this object.
        /// </remarks>
        public ICertificateValidatorEx? CertificateValidator { get; set; }

        /// <summary>
        /// The security policies channels accepted by the listener negotiate
        /// against, or <c>null</c> to use <see cref="SecurityPolicies.Default"/>.
        /// </summary>
        /// <remarks>
        /// Set this from the registry the application configured so a policy it
        /// contributed through <c>AddSecurityPolicy</c> is reachable by a
        /// connecting client.
        /// </remarks>
        public ISecurityPolicyRegistry? SecurityPolicyRegistry { get; set; }

        /// <summary>
        /// Gets or sets a reference to the table of namespaces for the server.
        /// </summary>
        /// <remarks>
        /// This is a thread safe object that may be updated by the application at any time.
        /// This table is used to lookup the NamespaceURI for the DataTypeEncodingId when decoding ExtensionObjects.
        /// If the NamespaceURI can be found the decoder will use the Factory to create an instance of a .NET object.
        /// The raw data is passed to application if the NamespaceURI cannot be found or there is no .NET class
        /// associated with the DataTypeEncodingId then.
        /// </remarks>
        /// <seealso cref="Factory" />
        public NamespaceTable? NamespaceUris { get; set; }

        /// <summary>
        /// Gets or sets a reference to the table of server URIs of the server.
        /// </summary>
        /// <remarks>
        /// This is a thread safe object that may be updated by the application at any time. The
        /// ServerIndex of an ExpandedNodeId in a message refers to it.
        /// </remarks>
        public StringTable? ServerUris { get; set; }

        /// <summary>
        /// Gets or sets the table of known encodeable objects.
        /// </summary>
        /// <remarks>
        /// This is a thread safe object that may be updated by the application at any time.
        /// This is a table of .NET types indexed by their DataTypeEncodingId.
        /// The decoder uses this table to automatically create the appropriate .NET objects when it
        /// encounters an ExtensionObject in the message being decoded.
        /// The table uses DataTypeEncodingIds with the URI explicitly specified so multiple channels
        /// with different servers can share the same table.
        /// The NamespaceUris table is used to lookup the NamespaceURI from the NamespaceIndex provide
        /// in the encoded message.
        /// </remarks>
        /// <seealso cref="NamespaceUris" />
        public IEncodeableFactory? Factory { get; set; }

        /// <summary>
        /// Indicates if the transport listener is used as an endpoint for a reverse connection.
        /// </summary>
        public bool ReverseConnectListener { get; set; }

        /// <summary>
        /// Indicates the max number of channels that can be created by the listener.
        /// 0 indicates no limit.
        /// </summary>
        public int MaxChannelCount { get; set; }

        /// <summary>
        /// The size of the listener socket's pending-connection backlog.
        /// 0 selects the transport default. A larger backlog absorbs bursts of
        /// simultaneous connects so they are not dropped by the OS before the
        /// accept loop can service them.
        /// </summary>
        public int ListenBacklog { get; set; }

        /// <summary>
        /// When <c>true</c>, a listener that implements
        /// <see cref="ITransportListenerAcceptControl"/> binds its address when
        /// opened but serves no connection until
        /// <see cref="ITransportListenerAcceptControl.StartAcceptingAsync"/> is
        /// called. Listeners that do not implement the interface ignore it.
        /// </summary>
        public bool DeferAccept { get; set; }

        /// <summary>
        /// Optional connection admission rate limiter consulted for each inbound
        /// connection before a channel is created. When <c>null</c>, no
        /// connection rate limiting is applied.
        /// </summary>
        public IConnectionRateLimiter? ConnectionRateLimiter { get; set; }

        /// <summary>
        /// The budget that bounds the memory the chunks of incomplete messages
        /// hold across all the channels of the listener. Pass the same instance
        /// to every listener of a server to bound them together.
        /// </summary>
        /// <remarks>
        /// When <c>null</c> (the default) the listener creates a budget of its
        /// own, sized by <see cref="ChunkReassemblyBudget.GetDefaultMaxBytes(int)"/>
        /// from the maximum message size of its endpoint configuration. Honored
        /// by the listeners that carry UA Secure Conversation: <c>opc.tcp</c> and
        /// <c>opc.wss</c>.
        /// </remarks>
        public ChunkReassemblyBudget? ChunkReassemblyBudget { get; set; }

        /// <summary>
        /// Optional authoritative session membership and read-only classification provider.
        /// Pass it to the quotas of every accepted UA Secure Conversation channel.
        /// </summary>
        /// <remarks>
        /// A standalone host without a provider has only legacy response-count hints, which
        /// cannot account for transfer, timeout or administrative closure.
        /// </remarks>
        public IServerSessionBindingProvider? SessionBindingProvider { get; set; }

        /// <summary>
        /// Gets or sets the server-owned isolation policy shared across transport listeners.
        /// </summary>
        public IServerResourceIsolationProvider? ResourceIsolationProvider { get; set; }

        /// <summary>
        /// Gets or sets the fixed deadline from physical connection admission to handshake completion.
        /// Must be positive and no greater than two minutes. Partial input does not extend it.
        /// An accepted ReverseHello handoff completes startup admission, allowing the client to save the connection.
        /// </summary>
        public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Gets or sets the shortest time the listener waits before it answers an invalid message with
        /// an Error message and closes the connection. Must not exceed <see cref="MaxTransportErrorDelay"/>.
        /// </summary>
        public TimeSpan MinTransportErrorDelay { get; set; }

        /// <summary>
        /// Gets or sets the longest time the listener waits before it answers an invalid message with
        /// an Error message and closes the connection. Zero turns the delay off; ten seconds is the maximum.
        /// </summary>
        /// <remarks>
        /// The listener waits a random time between <see cref="MinTransportErrorDelay"/> and this value, so
        /// that the response time does not reveal which check failed (OPC 10000-2 §6.3). Waiting connections
        /// still count against <see cref="MaxChannelCount"/> and are closed early when a new connection needs
        /// the slot. At most 100 connections of a listener wait at a time; further ones are closed at once.
        /// Honored by the forward <c>opc.tcp</c> listeners; other transports ignore it.
        /// </remarks>
        public TimeSpan MaxTransportErrorDelay { get; set; } =
            TimeSpan.FromMilliseconds(ServerConfiguration.DefaultMaxTransportErrorDelay);

        /// <summary>
        /// Indicates if Http listener requires mutual TLS
        /// Handled only by HttpsTransportListener
        /// In case true, the client should provide it's own valid TLS certificate to the TLS layer for the connection to succeed.
        /// </summary>
        public bool HttpsMutualTls { get; set; }

        /// <summary>
        /// Optional decorator applied to the byte transport of every channel
        /// accepted by the listener. When set, the raw transport is passed
        /// through this function and the returned transport is used instead,
        /// allowing an in-process diagnostic tap (for example the OPC UA Pcap
        /// capture binding) to observe wire-level chunks. When <c>null</c>
        /// (the default) the accepted transport is used unchanged and there is
        /// no runtime cost.
        /// </summary>
        /// <remarks>
        /// Honored by the <c>opc.tcp</c> listener; other transports ignore it.
        /// </remarks>
        public Func<IUaSCByteTransport, IUaSCByteTransport>? AcceptedTransportDecorator { get; set; }

        /// <summary>
        /// Optional callback invoked once for every channel accepted by the
        /// listener, immediately before the channel starts processing wire
        /// messages. A diagnostic binding uses it to subscribe to the
        /// channel's key-material notifications
        /// (<see cref="TcpListenerChannel.OnTokenActivated"/>). When <c>null</c>
        /// (the default) no callback is invoked.
        /// </summary>
        /// <remarks>
        /// ⚠️ Subscribing to the accepted channel grants access to symmetric
        /// channel keys; see the remarks on
        /// <see cref="TcpListenerChannel.OnTokenActivated"/>. Honored by the
        /// <c>opc.tcp</c> listener; other transports ignore it.
        /// </remarks>
        public Action<TcpListenerChannel>? OnAcceptedChannel { get; set; }
    }
}
