// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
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
            m_channelMappingVersion = (Source as ServiceMessageContext)?.MappingVersion;
            m_namespaceEpoch = Source.NamespaceUris.MappingEpoch;
            m_serverEpoch = Source.ServerUris.MappingEpoch;
            Options = options;
            m_clock = clock;
            m_channel = session.TransportChannel;
            string? profile = session.ConfiguredEndpoint.Description.TransportProfileUri;
            m_format = profile is Profiles.HttpsJsonTransport or Profiles.UaWssJsonTransport or
                Profiles.HttpsOpenApiTransport or Profiles.WssOpenApiTransport
                ? EncodingType.Json
                : EncodingType.Binary;
            JsonProfile = m_format == EncodingType.Json
                ? (Source as ServiceMessageContext)?.JsonEncodingProfile ?? JsonEncoderOptions.Compact
                : null;
            m_origin = new ComplexValueOrigin(this, Source);
            m_cache = new LazyTypeCache(CaptureMetadataAsync, Source, options, clock);
        }

        /// <summary>
        /// Gets the source of the generation's factory and mapping tables.
        /// </summary>
        internal IServiceMessageContext Source { get; }

        /// <summary>
        /// Gets the profile used for the session's JSON envelopes, if applicable.
        /// </summary>
        internal JsonEncoderOptions? JsonProfile { get; }

        /// <summary>
        /// Gets the traversal and conversion limit for the current wire encoding.
        /// </summary>
        internal int MaxNestingLevels => m_format == EncodingType.Json
            ? EncodingLimits.GetJsonNestingLimit(Source.MaxEncodingNestingLevels)
            : Source.MaxEncodingNestingLevels;

        /// <summary>
        /// Gets the immutable delivery settings.
        /// </summary>
        internal LazyComplexTypeOptions Options { get; }

        /// <summary>
        /// Gets a non-owning generation reference for borrowed application sessions.
        /// </summary>
        internal ComplexValueOrigin Origin => m_origin;

        /// <summary>
        /// Whether discovery still uses the application's current registrations.
        /// </summary>
        internal bool RegistrationsCurrent => Volatile.Read(ref m_cache).RegistrationsCurrent;

        /// <summary>
        /// Whether values still belong to the originating binding.
        /// </summary>
        internal bool IsCurrent => IsBindingCurrent &&
            ReferenceEquals(m_channel.MessageContext, Source) &&
            m_channelMappingVersion == (Source as ServiceMessageContext)?.MappingVersion &&
            m_namespaceEpoch == Source.NamespaceUris.MappingEpoch && m_serverEpoch == Source.ServerUris.MappingEpoch &&
            m_origin.Matches(Source);

        private bool IsBindingCurrent => Volatile.Read(ref m_retired) == 0 &&
            ReferenceEquals(m_session.NullableTransportChannel, m_channel);

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref m_retired, 1);
            return m_cache.DisposeAsync();
        }

        /// <summary>
        /// Gets a cleanup client that can dispatch only through the generation that received the handle.
        /// </summary>
        internal ISessionClient GetCleanupClient()
        {
            return m_session.GetBatchClient(this);
        }

        /// <summary>
        /// Counts one metadata wire request on this generation.
        /// </summary>
        internal void RecordMetadataRequest()
        {
            m_cache.RecordMetadataRequest();
        }

        /// <summary>
        /// Replaces only discovery state. The owning session serializes this with retirement.
        /// </summary>
        internal ValueTask ResetMetadataAsync()
        {
            var fresh = new LazyTypeCache(CaptureMetadataAsync, Source, Options, m_clock);
            return Interlocked.Exchange(ref m_cache, fresh).DisposeAsync();
        }

        /// <summary>
        /// Rejects an incompatible explicit relay before dispatch of any wire batch.
        /// </summary>
        internal void ValidateRelay(ExtensionObject value)
        {
            value.ValidateDestination(Source);
            if (value.CapturePolicy is ComplexValueOrigin origin)
            {
                origin.ValidateDestination(value.TypeId, value.Encoding, m_format, Source);
                origin.ValidateJsonProfile(JsonProfile);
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
        internal async ValueTask<T> PrepareAsync<T>(
            T request, CancellationToken ct, SessionClientBatched? batching = null) where T : class, IEncodeable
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
                var walker = new ComplexValueWalker(this, relay: true);
                walker.Walk(copy);
                if (walker.HasJsonRelay)
                {
                    // Visitor paths flatten arrays and do not describe the JSON containers around
                    // an inlined body. Let the wire encoder check the actual shape before batching.
                    using var encoder = new JsonEncoder(Stream.Null, Source, JsonProfile)
                    {
                        OperationBatchSize = batching == null ? 0 : GetOperationBatchSize(copy, batching)
                    };
                    copy.Encode(encoder);
                }
                return copy;
            }
            await ConvertAsync(copy, new ComplexValueWalker(this, relay: false), ct).ConfigureAwait(false);
            ThrowIfRetired();
            if (copy is CreateMonitoredItemsRequest create)
            {
                Prefetch(create.ItemsToCreate);
            }
            return copy;
        }

        /// <summary>
        /// Completes a response or notification as one unit, never publishing a partially converted copy.
        /// </summary>
        /// <typeparam name="T">The response or notification type.</typeparam>
        internal async ValueTask<T> DeliverAsync<T>(T original, CancellationToken ct) where T : class, IEncodeable
        {
            ComplexValueWalker? walker = null;
            try
            {
                ThrowIfRetired();
                if (Options.Delivery == ComplexTypeDelivery.Explicit ||
                    (original is ReadResponse read && CanDeliverAsReceived(read)))
                {
                    return original;
                }
                if (original is PublishResponse publish)
                {
                    NotificationDelivery.DetachDeferredBodies(publish.NotificationMessage);
                }
                else if (original is RepublishResponse republish)
                {
                    NotificationDelivery.DetachDeferredBodies(republish.NotificationMessage);
                }
                walker = new ComplexValueWalker(this, relay: false);
                var copy = (T)original.Clone();
                await ConvertAsync(copy, walker, ct).ConfigureAwait(false);
                ThrowIfRetired();
                return copy;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && original is IServiceResponse)
            {
                ArrayOf<string> paths = ex is ServiceResultException { Result: NotificationConversionError error }
                    ? error.Paths : walker == null ? [] : [.. walker.Paths];
                throw new ComplexTypeDeliveryException((IServiceResponse)original, paths, ex, Origin);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException) &&
                original is NotificationMessage)
            {
                bool retired = !IsCurrent || ex is ServiceResultException { Result: RetiredComplexValueOrigin };
                // A late Publish can have an older decoder than this delivery. Mapping replacement
                // also invalidates a decoder without requiring a new authenticated session.
                throw new ServiceResultException(new NotificationConversionError(
                    ex, walker == null ? [] : [.. walker.Paths], retired)
                {
                    CanRepublishNow = retired && m_session.Connected && !m_session.NotificationRecoveryInProgress &&
                        !m_session.Closing && ReferenceEquals(m_session.NullableTransportChannel, m_channel)
                });
            }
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

        private static uint GetOperationBatchSize(IEncodeable request, SessionClientBatched client)
        {
            // Only the generated service path goes through SessionClientBatched. Its top-level
            // lists are operation lists; the request header and individual operations are not split.
            OperationLimits limits = client.OperationLimits;
            return request switch
            {
                BrowseNextRequest when client.ServerCapabilities.MaxBrowseContinuationPoints is > 0 and var points =>
                    limits.MaxNodesPerBrowse == 0 ? points : Math.Min(points, limits.MaxNodesPerBrowse),
                BrowseRequest or BrowseNextRequest => limits.MaxNodesPerBrowse,
                TranslateBrowsePathsToNodeIdsRequest => limits.MaxNodesPerTranslateBrowsePathsToNodeIds,
                RegisterNodesRequest or UnregisterNodesRequest => limits.MaxNodesPerRegisterNodes,
                ReadRequest => limits.MaxNodesPerRead,
                WriteRequest => limits.MaxNodesPerWrite,
                HistoryReadRequest read when read.HistoryReadDetails.TypeId == DataTypeIds.ReadEventDetails ||
                    read.HistoryReadDetails.TryGetValue(out ReadEventDetails? _) => limits.MaxNodesPerHistoryReadEvents,
                HistoryReadRequest => limits.MaxNodesPerHistoryReadData,
                HistoryUpdateRequest update when update.HistoryUpdateDetails.Count > 0 &&
                    IsEventUpdate(update.HistoryUpdateDetails[0]) => limits.MaxNodesPerHistoryUpdateEvents,
                HistoryUpdateRequest => limits.MaxNodesPerHistoryUpdateData,
                CallRequest => limits.MaxNodesPerMethodCall,
                CreateMonitoredItemsRequest or ModifyMonitoredItemsRequest or SetMonitoringModeRequest or
                    DeleteMonitoredItemsRequest => limits.MaxMonitoredItemsPerCall,
                SetTriggeringRequest links when limits.MaxMonitoredItemsPerCall > 0 &&
                    links.LinksToAdd.Count + links.LinksToRemove.Count > limits.MaxMonitoredItemsPerCall =>
                    (uint)SessionClientBatched.TriggeringBatches(
                        links.LinksToAdd.Count, links.LinksToRemove.Count, limits.MaxMonitoredItemsPerCall)
                        .Max(batch => Math.Max(batch.AddEnd - batch.AddStart, batch.RemoveEnd - batch.RemoveStart)),
                AddNodesRequest or AddReferencesRequest or DeleteNodesRequest or DeleteReferencesRequest =>
                    limits.MaxNodesPerNodeManagement,
                _ => 0
            };

            static bool IsEventUpdate(ExtensionObject first)
            {
                return first.TypeId == DataTypeIds.UpdateEventDetails ||
                    first.TypeId == DataTypeIds.DeleteEventDetails ||
                    first.TryGetValue(out UpdateEventDetails? _) || first.TryGetValue(out DeleteEventDetails? _);
            }
        }

        private void Prefetch(ArrayOf<MonitoredItemCreateRequest> requests)
        {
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
                GetCache().Prefetch([.. ids]);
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
                            child is IVisitableEncodeable or IStructure)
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

        private async ValueTask ConvertAsync(IEncodeable copy, ComplexValueWalker walker, CancellationToken ct)
        {
            walker.Walk(copy);
            if (walker.Bodies.Count == 0)
            {
                return;
            }
            long started = m_clock.GetTimestamp();
            CancellationTokenSource? deadline = null;
            CancellationTokenSource? linked = null;
            try
            {
                for (int round = 0; walker.Bodies.Count != 0; round++)
                {
                    if (round >= MaxNestingLevels)
                    {
                        throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                            "Too many nested complex value frontiers.");
                    }
                    ct.ThrowIfCancellationRequested();
                    var results = new ExtensionObject[walker.Bodies.Count];
                    if (results.Length == 1 || HasSingleWireType(walker.Bodies))
                    {
                        ExtensionObject body = walker.Bodies[0];
                        (ComplexTypeCoordinator owner, EncodingType encoding) = GetSource(body);
                        LazyTypeCache cache = owner.GetCache();
                        IServiceMessageContext image = cache.FindCached(body.TypeId, encoding) ??
                            await cache.EnsureAsync([body.TypeId], encoding, DiscoveryToken())
                                .ConfigureAwait(false);
                        for (int i = 0; i < results.Length; i++)
                        {
                            if (i != 0)
                            {
                                CheckDeadline();
                            }
                            results[i] = Decode(owner, image, walker, i);
                        }
                        ValidateSource(owner, cache);
                    }
                    else
                    {
                        var groups = Enumerable.Range(0, results.Length).GroupBy(i => GetSource(walker.Bodies[i]));
                        foreach (var group in groups)
                        {
                            ComplexTypeCoordinator owner = group.Key.Owner;
                            ArrayOf<ExpandedNodeId> ids = [.. group.Select(i => walker.Bodies[i].TypeId).Distinct()];
                            CancellationToken token = DiscoveryToken();
                            LazyTypeCache cache = owner.GetCache();
                            IServiceMessageContext image = await cache
                                .EnsureAsync(ids, group.Key.Encoding, token).ConfigureAwait(false);
                            foreach (int i in group)
                            {
                                token.ThrowIfCancellationRequested();
                                results[i] = Decode(owner, image, walker, i);
                            }
                            ValidateSource(owner, cache);
                        }
                    }
                    walker.Walk(copy, results);
                    walker.Walk(copy);
                    CheckDeadline();
                }
            }
            catch (OperationCanceledException ex) when (deadline?.IsCancellationRequested == true &&
                !ct.IsCancellationRequested)
            {
                throw new ServiceResultException(StatusCodes.BadTimeout, "Complex value resolution timed out.", ex);
            }
            finally
            {
                linked?.Dispose();
                deadline?.Dispose();
                m_cache.ResolutionDuration.Record(m_clock.GetElapsedTime(started).TotalMilliseconds);
            }

            void CheckDeadline()
            {
                ct.ThrowIfCancellationRequested();
                if (m_clock.GetElapsedTime(started) >= Options.ResolutionTimeout)
                {
                    throw new ServiceResultException(StatusCodes.BadTimeout, "Complex value resolution timed out.");
                }
            }

            CancellationToken DiscoveryToken()
            {
                if (linked == null)
                {
                    TimeSpan remaining = Options.ResolutionTimeout - m_clock.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new ServiceResultException(StatusCodes.BadTimeout, "Complex value resolution timed out.");
                    }
                    deadline = m_clock.CreateCancellationTokenSource(remaining);
                    linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                }
                return linked.Token;
            }
        }

        private static bool HasSingleWireType(List<ExtensionObject> bodies)
        {
            ExtensionObject first = bodies[0];
            for (int i = 1; i < bodies.Count; i++)
            {
                ExtensionObject next = bodies[i];
                if (!ReferenceEquals(first.CapturePolicy, next.CapturePolicy) || first.TypeId != next.TypeId ||
                    first.Encoding != next.Encoding || first.RetainedEnvelopeEncoding != next.RetainedEnvelopeEncoding)
                {
                    return false;
                }
            }
            return true;
        }

        private (ComplexTypeCoordinator Owner, EncodingType Encoding) GetSource(ExtensionObject body)
        {
            ComplexTypeCoordinator owner = body.CapturePolicy is ComplexValueOrigin origin ? origin.GetOwner() : this;
            // JSON identifies the DataType even for an embedded binary or XML payload.
            EncodingType encoding = body.RetainedEnvelopeEncoding == EncodingType.Json
                ? EncodingType.Json : body.Encoding switch
                {
                    ExtensionObjectEncoding.Json => EncodingType.Json,
                    ExtensionObjectEncoding.Xml => EncodingType.Xml,
                    _ => EncodingType.Binary
                };
            return (owner, encoding);
        }

        private static ExtensionObject Decode(
            ComplexTypeCoordinator owner, IServiceMessageContext image, ComplexValueWalker walker, int index)
        {
            owner.ThrowIfRetired();
            ExtensionObject body = walker.Bodies[index];
            if (body.Encoding == ExtensionObjectEncoding.Json)
            {
                image = owner.Origin.Create(owner.Source, image.Factory);
            }
            if (!body.TryDecodeRetained(image, out IEncodeable? decoded, walker.Budget))
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError,
                    $"Could not decode application value at {walker.Paths[index]}.");
            }
            return new ExtensionObject(body.TypeId, decoded);
        }

        private void ValidateSource(ComplexTypeCoordinator owner, LazyTypeCache cache)
        {
            owner.ThrowIfRetired();
            if (!ReferenceEquals(cache, Volatile.Read(ref owner.m_cache)))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, "Type metadata changed during delivery.");
            }
            if (owner != this)
            {
                ComplexValueOrigin.ValidateMappings(owner.Source, Source);
            }
        }

        private LazyTypeCache GetCache()
        {
            LazyTypeCache cache = Volatile.Read(ref m_cache);
            if (!cache.RegistrationsCurrent)
            {
                m_session.InvalidateTypeMetadata(this);
                cache = Volatile.Read(ref m_cache);
            }
            return cache;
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
        private readonly long m_namespaceEpoch;
        private readonly long m_serverEpoch;
        private readonly long? m_channelMappingVersion;
        private readonly ITransportChannel m_channel;
        private readonly TimeProvider m_clock;
        private readonly EncodingType m_format;
        private LazyTypeCache m_cache;
        private readonly ComplexValueOrigin m_origin;
        private int m_retired;
    }
}
