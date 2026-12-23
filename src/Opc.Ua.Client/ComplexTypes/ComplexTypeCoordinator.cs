// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Owns the resolution state of one authenticated session generation. The transport
    /// never calls this module for discovery: it only receives local decode instructions.
    /// </summary>
    internal sealed class ComplexTypeCoordinator : IAsyncDisposable
    {
        /// <summary>
        /// Creates a private registration cache for the current service binding.
        /// </summary>
        internal ComplexTypeCoordinator(Session session, LazyComplexTypeOptions options, TimeProvider clock)
        {
            m_session = session;
            Source = session.MessageContext;
            Options = options;
            m_clock = clock;
            m_channel = session.TransportChannel;
            string? profile = session.ConfiguredEndpoint.Description.TransportProfileUri;
            m_format = profile is Profiles.HttpsJsonTransport or Profiles.UaWssJsonTransport or
                Profiles.HttpsOpenApiTransport or Profiles.WssOpenApiTransport
                ? EncodingType.Json
                : EncodingType.Binary;
            m_origin = new ComplexValueOrigin(this, Source);
            m_cache = new LazyTypeCache(CaptureMetadataAsync, Source, options, clock);
        }

        /// <summary>
        /// Gets the source of the generation's factory and mapping tables.
        /// </summary>
        internal IServiceMessageContext Source { get; }

        /// <summary>
        /// Gets the immutable delivery settings.
        /// </summary>
        internal LazyComplexTypeOptions Options { get; }

        /// <summary>
        /// Gets a non-owning generation reference for borrowed application sessions.
        /// </summary>
        internal ComplexValueOrigin Origin => m_origin;

        /// <summary>
        /// Counts one metadata wire request on this generation.
        /// </summary>
        internal void RecordMetadataRequest()
        {
            m_cache.RecordMetadataRequest();
        }

        /// <summary>
        /// Whether values still belong to the originating binding.
        /// </summary>
        internal bool IsCurrent => Volatile.Read(ref m_retired) == 0 &&
            ReferenceEquals(m_session.NullableTransportChannel, m_channel) &&
            ReferenceEquals(m_channel.MessageContext, Source) && m_origin.Matches(Source);

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref m_retired, 1);
            return m_cache.DisposeAsync();
        }

        /// <summary>
        /// Copies only per-message settings, preserving transport table updates and notification deferral.
        /// </summary>
        internal IServiceMessageContext ResponseContext(IServiceMessageContext source)
        {
            return new ServiceMessageContext(source.Telemetry, source.Factory)
            {
                NamespaceUris = source.NamespaceUris,
                ServerUris = source.ServerUris,
                MaxArrayLength = source.MaxArrayLength,
                MaxStringLength = source.MaxStringLength,
                MaxByteStringLength = source.MaxByteStringLength,
                MaxMessageSize = source.MaxMessageSize,
                MaxDecoderRecoveries = source.MaxDecoderRecoveries,
                MaxEncodingNestingLevels = source.MaxEncodingNestingLevels,
                DeferNotificationBodies = source is ServiceMessageContext { DeferNotificationBodies: true },
                RecycleNotificationBodies = source is ServiceMessageContext { RecycleNotificationBodies: true },
                RetainedBodyPolicy = m_origin
            };
        }

        /// <summary>
        /// Starts speculative declaration lookup without waiting for the create response.
        /// </summary>
        internal void Prefetch(ArrayOf<MonitoredItemCreateRequest> requests)
        {
            if (Options.Delivery != ComplexTypeDelivery.Materialized)
            {
                return;
            }
            var ids = new HashSet<NodeId>(NodeIdComparer.Default);
            foreach (MonitoredItemCreateRequest item in requests)
            {
                if (item?.ItemToMonitor is { AttributeId: Attributes.Value } target && !target.NodeId.IsNull)
                {
                    ids.Add(target.NodeId);
                    if (ids.Count >= Options.MaxPendingTypes)
                    {
                        break;
                    }
                }
            }
            if (ids.Count != 0)
            {
                m_cache.Prefetch([.. ids]);
            }
        }

        /// <summary>
        /// Rejects an incompatible explicit relay before dispatch of any wire batch.
        /// </summary>
        internal void ValidateRelay(ExtensionObject value)
        {
            value.ValidateDestination(Source);
            if (value.RetentionPolicy is ComplexValueOrigin origin)
            {
                origin.ValidateDestination(value.TypeId, value.Encoding, m_format, Source);
            }
            if ((value.RetainedEnvelopeEncoding is EncodingType envelope && envelope != m_format) ||
                (value.Encoding == ExtensionObjectEncoding.Json && m_format != EncodingType.Json) ||
                ExpandedNodeId.ToNodeId(value.TypeId, Source.NamespaceUris).IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "Resolve the application value before changing its encoding or identifier mapping.");
            }
        }

        /// <summary>
        /// Validates the entire request before batching. Only the copy is modified.
        /// </summary>
        /// <typeparam name="T">The request type.</typeparam>
        internal async ValueTask<T> PrepareAsync<T>(T request, CancellationToken ct) where T : class, IServiceRequest
        {
            ThrowIfRetired();
            if (request is ReadRequest { RequestHeader.AdditionalHeader.IsNull: true })
            {
                // ReadValueId has no application fields. The caller's header is copied at the batch boundary.
                return request;
            }
            var copy = (T)request.Clone();
            if (Options.Delivery == ComplexTypeDelivery.Explicit)
            {
                new ComplexValueWalker(this, relay: true).Walk(copy);
                return copy;
            }
            await ConvertAsync(copy, new ComplexValueWalker(this, relay: false), ct).ConfigureAwait(false);
            ThrowIfRetired();
            return copy;
        }

        /// <summary>
        /// Completes a response or notification as one unit, never publishing a partially converted copy.
        /// </summary>
        /// <typeparam name="T">The response or notification type.</typeparam>
        internal async ValueTask<T> DeliverAsync<T>(T original, CancellationToken ct) where T : class, IEncodeable
        {
            if (Options.Delivery == ComplexTypeDelivery.Explicit)
            {
                return original;
            }
            if (original is ReadResponse read && IsCurrent && CanDeliverAsReceived(read))
            {
                return original;
            }
            var walker = new ComplexValueWalker(this, relay: false);
            try
            {
                ThrowIfRetired();
                var copy = (T)original.Clone();
                await ConvertAsync(copy, walker, ct).ConfigureAwait(false);
                ThrowIfRetired();
                return copy;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && original is IServiceResponse)
            {
                throw new ComplexTypeDeliveryException((IServiceResponse)original, [.. walker.Paths], ex);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException) &&
                original is NotificationMessage)
            {
                throw new ServiceResultException(new NotificationConversionError(ex, [.. walker.Paths]));
            }
        }

        private static bool CanDeliverAsReceived(ReadResponse response)
        {
            if (response.ResponseHeader is { AdditionalHeader.IsNull: false })
            {
                return false;
            }
            foreach (DataValue result in response.Results)
            {
                Variant value = result.WrappedValue;
                switch (value.TypeInfo.BuiltInType)
                {
                    case BuiltInType.ExtensionObject:
                        if (!value.TryGetValue(out ExtensionObject body) ||
                            !body.TryGetValue(out IEncodeable? child) ||
                            child is IApplicationValueContainer or IStructure)
                        {
                            return false;
                        }
                        break;
                    case BuiltInType.DataValue:
                    case BuiltInType.Variant:
                        return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Resolves a single envelope on explicit demand.
        /// </summary>
        internal async ValueTask<ExtensionObject> ResolveAsync(ExtensionObject raw, CancellationToken ct)
        {
            ThrowIfRetired();
            var root = new CallMethodResult { OutputArguments = [Variant.From(raw)] };
            await ConvertAsync(root, new ComplexValueWalker(this, relay: false), ct).ConfigureAwait(false);
            ThrowIfRetired();
            if (!root.OutputArguments[0].TryGetValue(out ExtensionObject typed) ||
                !typed.TryGetValue(out IEncodeable? _))
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError, "Cannot materialize this envelope.");
            }
            return typed;
        }

        private async ValueTask ConvertAsync(IEncodeable copy, ComplexValueWalker walker, CancellationToken ct)
        {
            walker.Walk(copy);
            if (walker.Bodies.Count == 0)
            {
                return;
            }
            long started = m_clock.GetTimestamp();
            using CancellationTokenSource deadline = m_clock.CreateCancellationTokenSource(Options.ResolutionTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            try
            {
                for (int round = 0; walker.Bodies.Count != 0; round++)
                {
                    if (round >= Source.MaxEncodingNestingLevels)
                    {
                        throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                            "Too many nested complex value frontiers.");
                    }
                    linked.Token.ThrowIfCancellationRequested();
                    var results = new ExtensionObject[walker.Bodies.Count];
                    var groups = Enumerable.Range(0, results.Length).GroupBy(i =>
                    {
                        ExtensionObject body = walker.Bodies[i];
                        ComplexTypeCoordinator owner = body.RetentionPolicy is ComplexValueOrigin origin
                            ? origin.GetOwner()
                            : this;
                        // Only JSON identifies the DataType regardless of the nested body encoding.
                        EncodingType encoding = body.RetainedEnvelopeEncoding == EncodingType.Json
                            ? EncodingType.Json : body.Encoding switch
                        {
                            ExtensionObjectEncoding.Json => EncodingType.Json,
                            ExtensionObjectEncoding.Xml => EncodingType.Xml,
                            _ => EncodingType.Binary
                        };
                        return (owner, encoding);
                    });
                    foreach (var group in groups)
                    {
                        ComplexTypeCoordinator owner = group.Key.owner;
                        ArrayOf<ExpandedNodeId> ids = [.. group.Select(i => walker.Bodies[i].TypeId).Distinct()];
                        IServiceMessageContext image = await owner.m_cache
                            .EnsureAsync(ids, group.Key.encoding, linked.Token).ConfigureAwait(false);
                        owner.ThrowIfRetired();
                        foreach (int i in group)
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            ExtensionObject body = walker.Bodies[i];
                            if (!body.TryDecodeRetained(image, out IEncodeable? decoded))
                            {
                                throw new ServiceResultException(StatusCodes.BadDecodingError,
                                    $"Could not decode application value at {walker.Paths[i]}.");
                            }
                            results[i] = new ExtensionObject(body.TypeId, decoded);
                        }
                        owner.ThrowIfRetired();
                    }
                    walker.Walk(copy, results);
                    walker.Walk(copy);
                }
                linked.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new ServiceResultException(StatusCodes.BadTimeout, "Complex value resolution timed out.", ex);
            }
            finally
            {
                m_cache.ResolutionDuration.Record(m_clock.GetElapsedTime(started).TotalMilliseconds);
            }
        }

        private ValueTask<SessionRequestContext> CaptureMetadataAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfRetired();
            return m_session.CaptureTypeMetadataAsync(this, ct);
        }

        private void ThrowIfRetired()
        {
            if (!IsCurrent)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, "The complex value binding has retired.");
            }
        }

        private readonly Session m_session;
        private readonly ITransportChannel m_channel;
        private readonly TimeProvider m_clock;
        private readonly EncodingType m_format;
        private readonly LazyTypeCache m_cache;
        private readonly ComplexValueOrigin m_origin;
        private int m_retired;
    }
}
