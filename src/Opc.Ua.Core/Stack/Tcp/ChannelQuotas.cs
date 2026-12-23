// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Stores various configuration parameters used by the channel.
    /// </summary>
    public class ChannelQuotas
    {
        /// <summary>
        /// Creates an object with default values.
        /// </summary>
        public ChannelQuotas(ServiceMessageContext messageContext)
        {
            MessageContext = messageContext;
            MaxMessageSize = TcpMessageLimits.DefaultMaxMessageSize;
            MaxBufferSize = TcpMessageLimits.DefaultMaxBufferSize;
            ChannelLifetime = TcpMessageLimits.DefaultChannelLifetime;
            SecurityTokenLifetime = TcpMessageLimits.DefaultSecurityTokenLifeTime;
        }

        /// <summary>
        /// The context to use when encoding/decoding messages.
        /// </summary>
        public IServiceMessageContext MessageContext { get; }

        /// <summary>
        /// Validator to use when handling certificates.
        /// </summary>
        public ICertificateValidatorEx? CertificateValidator { get; set; }

        /// <summary>
        /// Selects the crypto provider for operations performed on the channel,
        /// or <c>null</c> to use platform cryptography.
        /// </summary>
        /// <remarks>
        /// The channel resolves a provider once, when it is opened, and holds the
        /// result for its lifetime, in the same way it caches the security policy
        /// on its token. Nothing on a per message path consults this.
        /// </remarks>
        public ICryptoProviderRegistry? CryptoProviders { get; set; }

        /// <summary>
        /// The security policies the channel negotiates against, or <c>null</c>
        /// to use <see cref="SecurityPolicies.Default"/>.
        /// </summary>
        /// <remarks>
        /// Set this from the registry the application configured so a policy it
        /// contributed through <c>AddSecurityPolicy</c> is reachable by a peer.
        /// Leaving it <c>null</c> keeps the built-in policy set, which is what a
        /// caller that configures nothing gets.
        /// </remarks>
        public ISecurityPolicyRegistry? SecurityPolicyRegistry { get; set; }

        /// <summary>
        /// The maximum size for a message sent or received.
        /// </summary>
        public int MaxMessageSize { get; set; }

        /// <summary>
        /// The maximum size for the send or receive buffers.
        /// </summary>
        public int MaxBufferSize { get; set; }

        /// <summary>
        /// The default lifetime for the channel in milliseconds.
        /// </summary>
        public int ChannelLifetime { get; set; }

        /// <summary>
        /// The default lifetime for a security token in milliseconds.
        /// </summary>
        public int SecurityTokenLifetime { get; set; }

        /// <summary>
        /// The budget that bounds the memory the chunks of incomplete messages
        /// hold across all the channels created with these quotas, or
        /// <c>null</c> to bound each channel only by its negotiated message size
        /// and chunk count.
        /// </summary>
        /// <remarks>
        /// A channel reads this once, when it is created. A transport listener
        /// sets it before it accepts connections, so that all its channels - and
        /// all the listeners of a server - share one budget.
        /// </remarks>
        public ChunkReassemblyBudget? ChunkReassemblyBudget { get; set; }

        /// <summary>
        /// The server's authoritative session binding lookup, shared by all its channels.
        /// </summary>
        /// <remarks>
        /// Without this optional capability, standalone channels retain legacy response-based
        /// membership hints only. Those hints cannot establish identity or trusted capacity.
        /// </remarks>
        public IServerSessionBindingProvider? SessionBindingProvider { get; set; }

        /// <summary>
        /// Gets or sets the shared fail-fast admission policy for retained incoming messages.
        /// </summary>
        public IServerResourceIsolationProvider? ResourceIsolationProvider { get; set; }

        /// <summary>
        /// Gets or sets the fixed startup handshake deadline inherited from the listener.
        /// Must be positive and no greater than two minutes.
        /// </summary>
        public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Delays the Error message and the close after an invalid message, or <c>null</c>
        /// to answer and close at once. Set by the listener before it accepts connections.
        /// </summary>
        internal TransportErrorDelay? TransportErrorDelay { get; set; }

        /// <summary>
        /// Bounds incomplete-message retention even when the channel lifetime is unset.
        /// Non-positive values use the same default as a newly configured channel,
        /// without changing the lifetime used by other channel operations.
        /// </summary>
        internal int MessageAssemblyLifetime =>
            ChannelLifetime > 0 ? ChannelLifetime : TcpMessageLimits.DefaultChannelLifetime;

        /// <summary>
        /// Shares assembly-deadline checks across channels using these quotas and the same clock.
        /// </summary>
        internal MessageAssemblyScheduler MessageAssemblyScheduler { get; } = new();
    }
}
