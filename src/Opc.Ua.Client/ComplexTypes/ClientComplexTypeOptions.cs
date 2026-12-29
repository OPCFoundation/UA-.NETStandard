// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.Client.ComplexTypes;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Selects how a client discovers server-defined types and delivers application structures.
    /// </summary>
    public enum ComplexTypeMode
    {
        /// <summary>
        /// Decode registered types normally. The application decides whether to load more types.
        /// </summary>
        Manual,

        /// <summary>
        /// Load the server's type system on initial connection. After recreation, restore subscriptions
        /// before reloading types in the background. Unknown values can remain encoded during the reload.
        /// </summary>
        Full,

        /// <summary>
        /// Discover missing types and decode application structures before delivering results and notifications.
        /// </summary>
        OnDemand,

        /// <summary>
        /// Preserve envelopes until the application explicitly resolves them.
        /// </summary>
        Explicit
    }

    /// <summary>
    /// Immutable client session policy. Discovery limits apply to OnDemand and Explicit modes.
    /// </summary>
    public sealed record ClientComplexTypeOptions
    {
        /// <summary>
        /// Gets the loading and delivery mode. The default does not initiate discovery.
        /// </summary>
        public ComplexTypeMode Mode { get; init; } = ComplexTypeMode.Manual;

        /// <summary>
        /// Gets the sliding lifetime of an unused type. Null disables idle expiry.
        /// </summary>
        public TimeSpan? TypeIdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Gets the optional maximum number of distinct discovered types, including dependencies.
        /// </summary>
        public int? MaxCachedTypes { get; init; }

        /// <summary>
        /// Gets the resolution deadline shared by all values of one response or message.
        /// </summary>
        public TimeSpan ResolutionTimeout { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Gets the maximum number of outstanding discovery keys.
        /// </summary>
        public int MaxPendingTypes { get; init; } = 1024;

        /// <summary>
        /// Gets the maximum number of types in one dependency closure. For a legacy
        /// dictionary load this also bounds the total number of dictionary entries.
        /// </summary>
        public int MaxTypesPerLoad { get; init; } = 256;

        /// <summary>
        /// Gets the aggregate limit on opaque bodies across all nested resolution rounds of one delivery.
        /// </summary>
        public int MaxBodiesPerDelivery { get; init; } = 65_536;

        /// <summary>
        /// Creates an independent type builder per on-demand discovery batch. The default supports NativeAOT.
        /// </summary>
        public Func<IComplexTypeFactory> TypeBuilderFactory { get; init; } =
            static () => new DefaultComplexTypeFactory();

        /// <summary>
        /// Gets the policy used in the absence of a session or factory selection.
        /// </summary>
        internal static ClientComplexTypeOptions Manual { get; } = new();

        /// <summary>
        /// Prefers on-demand discovery on supported channels when the application did not select a mode.
        /// </summary>
        internal static ClientComplexTypeOptions ManagedDefault { get; } = new()
        {
            Mode = ComplexTypeMode.OnDemand,
            IsManagedDefault = true
        };

        private bool IsManagedDefault { get; init; }

        /// <summary>
        /// Gets the loader supplied by the host for full discovery.
        /// </summary>
        internal IComplexTypeSystemFactory? SystemFactory { get; init; }

        /// <summary>
        /// Gets when the session acquires definitions, independently of the application representation.
        /// </summary>
        internal ComplexTypeDiscovery Discovery => Mode switch
        {
            ComplexTypeMode.Manual => ComplexTypeDiscovery.Manual,
            ComplexTypeMode.Full => ComplexTypeDiscovery.Full,
            ComplexTypeMode.OnDemand or ComplexTypeMode.Explicit => ComplexTypeDiscovery.OnDemand,
            _ => throw new ArgumentOutOfRangeException(nameof(Mode))
        };

        /// <summary>
        /// Gets the application representation, independent of which types are cached.
        /// </summary>
        internal ComplexTypeDelivery Delivery => Mode switch
        {
            ComplexTypeMode.Manual or ComplexTypeMode.Full => ComplexTypeDelivery.Registered,
            ComplexTypeMode.OnDemand => ComplexTypeDelivery.Materialized,
            ComplexTypeMode.Explicit => ComplexTypeDelivery.Explicit,
            _ => throw new ArgumentOutOfRangeException(nameof(Mode))
        };

        /// <summary>
        /// Inherits a factory selection when the caller did not set a policy.
        /// </summary>
        internal static ClientComplexTypeOptions? Resolve(
            ClientComplexTypeOptions? options,
            ISessionFactory? factory)
        {
            ClientComplexTypeOptions? configured = factory switch
            {
                DefaultSessionFactory direct => direct.ComplexTypes,
                ChannelManagerSessionFactory shared => shared.ComplexTypes,
                ManagedSessionFactory wrapper => wrapper.ComplexTypes,
                _ => null
            };
            if (options is { IsManagedDefault: true } && configured != null)
            {
                options = configured;
            }
            if (options != null && configured != null && !options.Matches(configured))
            {
                throw new ArgumentException(
                    "The session and its factory specify different complex type settings.", nameof(options));
            }
            options ??= configured;
            options?.Validate();
            return options;
        }

        /// <summary>
        /// Compare session settings, not the full loader supplied by a DI container. Only on-demand
        /// discovery depends on the cache bounds, resolution deadline and per-batch builder.
        /// </summary>
        internal bool Matches(ClientComplexTypeOptions? other)
        {
            return Mode == other?.Mode && (Discovery != ComplexTypeDiscovery.OnDemand || this == other);
        }

        /// <summary>
        /// Selects the effective policy before a session acquires any resources. A managed lease
        /// forwards decoding to its physical channel, which may be supplied by the application.
        /// </summary>
        internal ClientComplexTypeOptions ForChannel(ITransportChannel channel)
        {
            Validate();
            if (Discovery == ComplexTypeDiscovery.OnDemand)
            {
                ITransportChannel transport = channel is ManagedTransportChannelLease lease
                    ? lease.Entry.Underlying ?? channel : channel;
                if (transport is not IResponsePolicyChannel)
                {
                    if (IsManagedDefault && Mode == ComplexTypeMode.OnDemand)
                    {
                        return Manual;
                    }
                    throw new ServiceResultException(StatusCodes.BadNotSupported,
                        "The session transport does not support per-request application value delivery.");
                }
            }
            return this;
        }

        /// <summary>
        /// Rejects invalid modes and resource bounds before use.
        /// </summary>
        internal void Validate()
        {
            if (Mode is not (ComplexTypeMode.Manual or ComplexTypeMode.Full or
                ComplexTypeMode.OnDemand or ComplexTypeMode.Explicit))
            {
                throw new ArgumentOutOfRangeException(nameof(Mode));
            }
            if (ResolutionTimeout <= TimeSpan.Zero || ResolutionTimeout.TotalMilliseconds >= uint.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(ResolutionTimeout));
            }
            if (TypeIdleTimeout is TimeSpan idle &&
                (idle <= TimeSpan.Zero || idle.TotalMilliseconds >= uint.MaxValue))
            {
                throw new ArgumentOutOfRangeException(nameof(TypeIdleTimeout));
            }
            if (MaxCachedTypes is <= 0 || MaxPendingTypes <= 0 || MaxTypesPerLoad <= 0 || MaxBodiesPerDelivery <= 0)
            {
                throw new ArgumentException("Complex type cache and discovery limits must be positive.");
            }
            if (TypeBuilderFactory == null)
            {
                throw new ArgumentNullException(nameof(TypeBuilderFactory));
            }
        }
    }

    /// <summary>
    /// When the session discovers definitions.
    /// </summary>
    internal enum ComplexTypeDiscovery
    {
        /// <summary>
        /// The application owns type loading.
        /// </summary>
        Manual,

        /// <summary>
        /// Discover all supported types at connection time.
        /// </summary>
        Full,

        /// <summary>
        /// Use the session generation's bounded discovery cache.
        /// </summary>
        OnDemand
    }

    /// <summary>
    /// How the session delivers application structures.
    /// </summary>
    internal enum ComplexTypeDelivery
    {
        /// <summary>
        /// Decode using the registered codecs during receipt.
        /// </summary>
        Registered,

        /// <summary>
        /// Resolve the entire response or notification before delivering it.
        /// </summary>
        Materialized,

        /// <summary>
        /// Preserve envelopes until the application explicitly resolves them.
        /// </summary>
        Explicit
    }
}
