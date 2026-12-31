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
        internal ComplexTypeCoordinator(Session session, ClientComplexTypeOptions options, TimeProvider clock)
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
            m_bareJson = profile == Profiles.HttpsOpenApiTransport;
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
        internal ClientComplexTypeOptions Options { get; }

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
            m_namespaceEpoch == Source.NamespaceUris.MappingEpoch &&
            m_serverEpoch == Source.ServerUris.MappingEpoch &&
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
            bool relay = Options.Delivery == ComplexTypeDelivery.Explicit;
            long started = relay ? 0 : m_clock.GetTimestamp();
            var copy = (T)request.Clone();
            var walker = new ComplexValueWalker(this, relay, preparingRequest: true);
            if (relay)
            {
                walker.Walk(copy);
            }
            else
            {
                await ConvertAsync(copy, walker, started, ct).ConfigureAwait(false);
                ThrowIfRetired();
            }
            if (walker.HasOpaqueRelay)
            {
                if (batching != null && copy is IServiceRequest service)
                {
                    batching.ValidateRelayBatches(service, ValidateRelayMessage, ct);
                }
                else
                {
                    ValidateRelayMessage(copy);
                }
            }
            if (!relay && copy is CreateMonitoredItemsRequest create)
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
            long started = m_clock.GetTimestamp();
            while (true)
            {
                LazyTypeCache snapshot = Volatile.Read(ref m_cache);
                try
                {
                    return await DeliverOnceAsync(original, snapshot, started, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ComplexTypeDeliveryException or ServiceResultException &&
                    CanRetryMetadata(snapshot, started, ct))
                {
                    // Only the cache retired. Start from the unchanged receipt, never repeat the service.
                }
            }
        }

        private bool CanRetryMetadata(LazyTypeCache snapshot, long started, CancellationToken ct)
        {
            return !ct.IsCancellationRequested &&
                !ReferenceEquals(snapshot, Volatile.Read(ref m_cache)) &&
                IsCurrent &&
                m_clock.GetElapsedTime(started) < Options.ResolutionTimeout;
        }

        private async ValueTask<T> DeliverOnceAsync<T>(
            T original, LazyTypeCache snapshot, long started, CancellationToken ct) where T : class, IEncodeable
        {
            ComplexValueWalker? walker = null;
            CapturedBodyBudget? budget = null;
            int cachedIndex = -1;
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
                T? copy = null;
                if (original is ReadResponse batch &&
                    batch.GetType() == typeof(ReadResponse) &&
                    batch.ResponseHeader is { AdditionalHeader.IsNull: true } &&
                    batch.Results.Count > 0 &&
                    batch.Results.Count <= Options.MaxBodiesPerDelivery &&
                    batch.Results[0].WrappedValue.TryGetValue(out ExtensionObject first) &&
                    CanReplayBinary(first) &&
                    HasSingleWireType(batch.Results, first))
                {
                    cachedIndex = 0;
                    CheckDeadline(started, ct);
                    LazyTypeCache cache = GetCache();
                    if (cache.FindCached(first.TypeId, EncodingType.Binary) is { } image)
                    {
                        budget = new CapturedBodyBudget(Options.MaxBodiesPerDelivery, batch.Results.Count);
                        var values = new DataValue[batch.Results.Count];
                        bool leaf = true;
                        for (int i = 0; i < values.Length; i++)
                        {
                            cachedIndex = i;
                            DataValue value = batch.Results[i];
                            ExtensionObject typed = DecodeCached(value.WrappedValue.GetExtensionObject(),
                                cache, image, budget, started, ct, out bool isLeaf);
                            leaf &= isLeaf;
                            values[i] = value.WithWrappedValue(Variant.From(typed));
                        }
                        // Only Results carries application data here. Never overwrite a received value
                        // or clone an entire results array just to replace it.
                        copy = (T)(IEncodeable)new ReadResponse
                        {
                            ResponseHeader = batch.ResponseHeader,
                            DiagnosticInfos = batch.DiagnosticInfos,
                            Results = ArrayOf.Wrapped(values)
                        };
                        if (leaf)
                        {
                            CompleteLeafDelivery(budget, started, ct);
                            return copy;
                        }
                    }
                    cachedIndex = -1;
                }
                copy ??= (T)original.Clone();
                walker = new ComplexValueWalker(this, relay: false, budget);
                await ConvertAsync(copy, walker, started, ct, budget == null ? 0 : 1).ConfigureAwait(false);
                ValidateSource(this, snapshot);
                return copy;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && original is IServiceResponse)
            {
                ArrayOf<string> paths = ex is ServiceResultException { Result: NotificationConversionError error }
                    ? error.Paths : cachedIndex >= 0 ? [$"ReadResponse.Results[{cachedIndex}].Body"] :
                        walker == null ? [] : [.. walker.Paths];
                if (cachedIndex >= 0 && budget != null)
                {
                    RecordResolution(started);
                }
                throw new ComplexTypeDeliveryException((IServiceResponse)original, paths, ex, Origin);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException) &&
                original is NotificationMessage)
            {
                bool disconnected = ex is ServiceResultException failure &&
                    (ManagedTransportChannelLease.IsTransientChannelError(failure.StatusCode) ||
                        failure.StatusCode == StatusCodes.BadSessionIdInvalid ||
                        failure.StatusCode == StatusCodes.BadSessionClosed ||
                        failure.StatusCode == StatusCodes.BadSessionNotActivated);
                bool retired = !IsCurrent ||
                    disconnected ||
                    ex is ServiceResultException { Result: RetiredComplexValueOrigin };
                // A late Publish can have an older decoder than this delivery. Mapping replacement
                // also invalidates a decoder without requiring a new authenticated session.
                throw new ServiceResultException(new NotificationConversionError(
                    ex, walker == null ? [] : [.. walker.Paths], retired)
                {
                    CanRepublishNow = retired &&
                        (!disconnected || !IsCurrent) &&
                        m_session.Connected &&
                        !m_session.NotificationRecoveryInProgress &&
                        !m_session.Closing &&
                        ReferenceEquals(m_session.NullableTransportChannel, m_channel)
                });
            }
        }

        /// <summary>
        /// Resolves a single envelope on explicit demand.
        /// </summary>
        internal async ValueTask<ExtensionObject> ResolveAsync(ExtensionObject raw, CancellationToken ct)
        {
            long started = m_clock.GetTimestamp();
            while (true)
            {
                ThrowIfRetired();
                LazyTypeCache cache = GetCache();
                try
                {
                    return await ResolveOnceAsync(raw, cache, started, ct).ConfigureAwait(false);
                }
                catch (ServiceResultException) when (CanRetryMetadata(cache, started, ct))
                {
                    // A fresh copy must use a single metadata generation for all nested bodies.
                }
            }
        }

        private async ValueTask<ExtensionObject> ResolveOnceAsync(
            ExtensionObject raw, LazyTypeCache cache, long started, CancellationToken ct)
        {
            CapturedBodyBudget? budget = null;
            if (CanReplayBinary(raw))
            {
                CheckDeadline(started, ct);
                if (cache.FindCached(raw.TypeId, EncodingType.Binary) is { } image)
                {
                    budget = new CapturedBodyBudget(Options.MaxBodiesPerDelivery);
                    try
                    {
                        raw = DecodeCached(raw, cache, image, budget, started, ct, out bool leaf);
                        if (leaf)
                        {
                            CompleteLeafDelivery(budget, started, ct);
                            return raw;
                        }
                    }
                    catch
                    {
                        RecordResolution(started);
                        throw;
                    }
                }
            }
            var root = new CallMethodResult { OutputArguments = [Variant.From(raw)] };
            await ConvertAsync(root, new ComplexValueWalker(this, relay: false, budget), started, ct,
                budget == null ? 0 : 1).ConfigureAwait(false);
            ValidateSource(this, cache);
            if (!root.OutputArguments[0].TryGetValue(out ExtensionObject typed) ||
                !typed.TryGetValue(out IEncodeable? _))
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError, "Cannot materialize this envelope.");
            }
            return typed;
        }

        private void ValidateRelayMessage(IEncodeable request)
        {
            if (JsonProfile == null)
            {
                // Stream.Null has no position. The binary encoder needs one to check message size.
                using var binary = new BinaryEncoder(Source);
                binary.EncodeMessage(request, request.BinaryEncodingId);
                return;
            }

            // REST routes by URL; the other JSON transports include UaTypeId in the message.
            using var json = new JsonEncoder(Stream.Null, Source, JsonProfile);
            json.EncodeMessage(request, m_bareJson ? ExpandedNodeId.Null : request.TypeId);
            // EncodeMessage measures the fields between the root braces. Count those braces too.
            int length = json.Close();
            if (Source.MaxMessageSize > 0 && length > Source.MaxMessageSize)
            {
                throw ServiceResultException.Create(StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}", Source.MaxMessageSize, length);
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

        private async ValueTask ConvertAsync(
            IEncodeable copy, ComplexValueWalker walker, long started, CancellationToken ct, int firstRound = 0)
        {
            CancellationTokenSource? deadline = null;
            CancellationTokenSource? linked = null;
            bool converting = firstRound != 0;
            try
            {
                // A cached outer codec can still expose an unknown nested type.
                walker.Walk(copy);
                if (walker.Bodies.Count == 0 && firstRound == 0)
                {
                    return;
                }
                CheckDeadline(started, ct);
                converting = true;
                for (int round = firstRound; walker.Bodies.Count != 0; round++)
                {
                    if (round >= MaxNestingLevels)
                    {
                        throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                            "Too many nested complex value frontiers.");
                    }
                    var results = new ExtensionObject[walker.Bodies.Count];
                    if (results.Length == 1 || HasSingleWireType(walker.Bodies))
                    {
                        ExtensionObject body = walker.Bodies[0];
                        (ComplexTypeCoordinator owner, EncodingType encoding) = GetSource(body);
                        LazyTypeCache cache = owner.GetCache();
                        IServiceMessageContext image = cache.FindCached(body.TypeId, encoding) ??
                            await cache.EnsureAsync([body.TypeId], encoding, DiscoveryToken())
                                .ConfigureAwait(false);
                        walker.Budget.BeginReplayGroup(results.Length);
                        for (int i = 0; i < results.Length; i++)
                        {
                            CheckDeadline(started, ct);
                            results[i] = Decode(owner, image, walker, i);
                        }
                        ValidateSource(owner, cache);
                    }
                    else
                    {
                        var groups = Enumerable.Range(0, results.Length).GroupBy(i => GetSource(walker.Bodies[i]));
                        foreach (IGrouping<(ComplexTypeCoordinator Owner, EncodingType Encoding), int> group in groups)
                        {
                            ComplexTypeCoordinator owner = group.Key.Owner;
                            ArrayOf<ExpandedNodeId> ids = [.. group.Select(i => walker.Bodies[i].TypeId).Distinct()];
                            LazyTypeCache cache = owner.GetCache();
                            IServiceMessageContext image = await cache
                                .EnsureAsync(ids, group.Key.Encoding, DiscoveryToken()).ConfigureAwait(false);
                            walker.Budget.BeginReplayGroup(group.Count());
                            foreach (int i in group)
                            {
                                CheckDeadline(started, ct);
                                results[i] = Decode(owner, image, walker, i);
                            }
                            ValidateSource(owner, cache);
                        }
                    }
                    CheckDeadline(started, ct);
                    walker.Walk(copy, results);
                    CheckDeadline(started, ct);
                    walker.Walk(copy);
                    CheckDeadline(started, ct);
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
                if (converting)
                {
                    RecordResolution(started);
                }
            }

            CancellationToken DiscoveryToken()
            {
                TimeSpan remaining = CheckDeadline(started, ct);
                if (deadline == null)
                {
                    deadline = m_clock.CreateCancellationTokenSource(remaining);
                    if (ct.CanBeCanceled)
                    {
                        linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                    }
                }
                return linked?.Token ?? deadline.Token;
            }
        }

        private bool CanReplayBinary(ExtensionObject value)
        {
            return value.RetainedEnvelopeEncoding == EncodingType.Binary &&
                value.Encoding == ExtensionObjectEncoding.Binary &&
                MaxNestingLevels >= 2 &&
                value.CapturePolicy is ComplexValueOrigin origin &&
                (ReferenceEquals(origin, Origin) || origin.BelongsTo(this));
        }

        private ExtensionObject DecodeCached(ExtensionObject value, LazyTypeCache cache, IServiceMessageContext image,
            CapturedBodyBudget budget, long started, CancellationToken ct, out bool leaf)
        {
            CheckDeadline(started, ct);
            budget.Charge();
            if (!value.TryDecodeRetained(image, out IEncodeable? decoded, budget))
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError,
                    "Could not decode the retained binary value.");
            }
            leaf = IsLeaf(decoded);
            ValidateSource(this, cache);
            CheckDeadline(started, ct);
            return new ExtensionObject(value.TypeId, decoded);
        }

        private bool IsLeaf(IEncodeable value)
        {
            // The generator omits the visitor for leaf codecs. Retained decoders reject hidden captures.
            if (value is not IVisitableEncodeable and not IStructure)
            {
                return true;
            }
            // The runtime Structure adapter can also prove a leaf from its concrete primitive layout.
            // Subclasses, optional fields, unions and abstract field types keep the normal traversal.
            if (value.GetType() != typeof(Encoders.Structure) || MaxNestingLevels < 3)
            {
                return false;
            }
            IReadOnlyList<IStructureField> fields = ((IStructure)value).GetFields();
            for (int i = 0; i < fields.Count; i++)
            {
                if (fields[i].TypeInfo.BuiltInType is not (>= BuiltInType.Boolean and <= BuiltInType.LocalizedText))
                {
                    return false;
                }
            }
            return true;
        }

        private void CompleteLeafDelivery(CapturedBodyBudget budget, long started, CancellationToken ct)
        {
            budget.CompleteInspection(0);
            ThrowIfRetired();
            CheckDeadline(started, ct);
            RecordResolution(started);
        }

        private void RecordResolution(long started)
        {
            m_cache.ResolutionDuration.Record(m_clock.GetElapsedTime(started).TotalMilliseconds);
        }

        private TimeSpan CheckDeadline(long started, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan remaining = Options.ResolutionTimeout - m_clock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                throw new ServiceResultException(StatusCodes.BadTimeout, "Complex value resolution timed out.");
            }
            return remaining;
        }

        private static bool HasSingleWireType(ArrayOf<DataValue> results, ExtensionObject first)
        {
            for (int i = 1; i < results.Count; i++)
            {
                if (!results[i].WrappedValue.TryGetValue(out ExtensionObject next) || !SameWireType(first, next))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool HasSingleWireType(List<ExtensionObject> bodies)
        {
            ExtensionObject first = bodies[0];
            for (int i = 1; i < bodies.Count; i++)
            {
                if (!SameWireType(first, bodies[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool SameWireType(ExtensionObject first, ExtensionObject next)
        {
            return ReferenceEquals(first.CapturePolicy, next.CapturePolicy) &&
                first.TypeId == next.TypeId &&
                first.Encoding == next.Encoding &&
                first.RetainedEnvelopeEncoding == next.RetainedEnvelopeEncoding;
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
        private readonly bool m_bareJson;
        private LazyTypeCache m_cache;
        private readonly ComplexValueOrigin m_origin;
        private int m_retired;
    }
}
