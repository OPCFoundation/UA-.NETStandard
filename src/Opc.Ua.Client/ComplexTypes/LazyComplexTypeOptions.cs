// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Determines how a session delivers application structures, independently of cache state.
    /// </summary>
    public enum ComplexTypeDelivery
    {
        /// <summary>
        /// Resolve the entire response or notification before delivering it.
        /// </summary>
        Materialized,

        /// <summary>
        /// Preserve envelopes until the application explicitly resolves them.
        /// </summary>
        Explicit
    }

    /// <summary>
    /// Session-local client type discovery settings. Omit these settings to retain legacy behavior.
    /// </summary>
    public sealed record LazyComplexTypeOptions
    {
        /// <summary>
        /// Gets the representation of application ExtensionObjects.
        /// </summary>
        public required ComplexTypeDelivery Delivery { get; init; }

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
        /// Creates an independent type builder for a batch. The default does not require dynamic code.
        /// </summary>
        public Func<IComplexTypeFactory> TypeBuilderFactory { get; init; } =
            static () => new DefaultComplexTypeFactory();

        /// <summary>
        /// Resolves the same factory defaults for DI and direct connections before either starts connecting.
        /// </summary>
        internal static LazyComplexTypeOptions? Resolve(
            LazyComplexTypeOptions? options,
            ISessionFactory? factory,
            bool eager)
        {
            LazyComplexTypeOptions? configured = factory switch
            {
                DefaultSessionFactory direct => direct.LazyComplexTypes,
                ChannelManagerSessionFactory shared => shared.LazyComplexTypes,
                ManagedSessionFactory wrapper => wrapper.LazyComplexTypes,
                _ => null
            };
            if (options != null && configured != null && options != configured)
            {
                throw new ArgumentException(
                    "The session and its factory specify different lazy complex type settings.", nameof(options));
            }
            options ??= configured;
            options?.Validate(eager);
            return options;
        }

        /// <summary>
        /// Rejects an incompatible transport before a session acquires any resources.
        /// </summary>
        internal void ValidateChannel(ITransportChannel channel)
        {
            Validate();
            if (channel is not IResponsePolicyChannel)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The session transport does not support per-request application value delivery.");
            }
        }

        /// <summary>
        /// Rejects contradictory configuration and invalid resource bounds before use.
        /// </summary>
        internal void Validate(bool eager = false)
        {
            if (eager)
            {
                throw new ArgumentException("Eager and lazy complex type loading cannot be enabled together.");
            }
            if (Delivery is not (ComplexTypeDelivery.Materialized or ComplexTypeDelivery.Explicit))
            {
                throw new ArgumentOutOfRangeException(nameof(Delivery));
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
}
