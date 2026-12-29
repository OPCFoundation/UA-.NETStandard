// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.Historian
{
    /// <summary>
    /// Snapshots reported events and queues them for background writes to an event historian.
    /// </summary>
    internal sealed class HistorianEventCapture : IAsyncDisposable
    {
        /// <summary>
        /// Starts event capture using the provider's field capabilities and bounded queue options.
        /// </summary>
        /// <param name="server">The server owning the capture pipeline.</param>
        /// <param name="provider">The event historian provider.</param>
        /// <param name="capabilities">The event fields and capabilities to capture.</param>
        /// <param name="options">The bounded queue and batching options.</param>
        /// <param name="timeProvider">The clock used for shutdown deadline scheduling.</param>
        /// <param name="cleanupStarted">
        /// Invoked when the provider consumer exceeds the shutdown deadline and remains active.
        /// </param>
        /// <param name="published">
        /// Completes when the node manager of the notifier is published, or with <c>false</c> when it is
        /// given up. The events wait for it, and are filtered with the capabilities the notifier then has.
        /// Null for a node manager that is part of the server.
        /// </param>
        public HistorianEventCapture(
            IServerInternal server,
            IHistorianProvider provider,
            HistorianNodeCapabilities capabilities,
            HistorianCaptureOptions? options = null,
            TimeProvider? timeProvider = null,
            Action<Task>? cleanupStarted = null,
            Task<bool>? published = null)
        {
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_provider = provider as IHistorianEventProvider ??
                throw new ArgumentException(
                    "The historian provider does not support event history.",
                    nameof(provider));
            m_captured = new CapturedEvents(capabilities ??
                throw new ArgumentNullException(nameof(capabilities)));
            m_options = options ?? new HistorianCaptureOptions();
            BoundedChannelOptions channelOptions = HistorianCaptureSink.CreateChannelOptions(m_options);
            m_timeProvider = timeProvider ??
                (server as ITimeProviderProvider)?.TimeProvider ??
                TimeProvider.System;
            m_cleanupStarted = cleanupStarted;
            m_published = published;
            m_logger = server.Telemetry.CreateLogger<HistorianEventCapture>();
            m_channel = Channel.CreateBounded<CaptureEvent>(
                channelOptions,
                OnEventDropped);
            m_shutdownCts = new CancellationTokenSource();
            try
            {
                CancellationToken shutdownToken = m_shutdownCts.Token;
                m_consumer = Task.Run(
                    () => ConsumeAsync(published, shutdownToken));
            }
            catch
            {
                m_shutdownCts.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Replaces the capabilities that select the captured events and their fields.
        /// </summary>
        /// <param name="capabilities">The capabilities of the notifier.</param>
        internal void ReplaceCapabilities(HistorianNodeCapabilities capabilities)
        {
            m_captured = new CapturedEvents(capabilities);
        }

        /// <summary>
        /// Number of events dropped by the capture pipeline.
        /// </summary>
        public long DroppedEventCount =>
            Interlocked.Read(ref m_droppedEvents);

        /// <summary>
        /// Number of captured events rejected by the historian provider.
        /// </summary>
        public long RejectedEventCount =>
            Interlocked.Read(ref m_rejectedEvents);

        /// <summary>
        /// Snapshots a reported event and attempts to queue it for historical capture.
        /// </summary>
        /// <remarks>
        /// The event is copied, because its source can change it once it is reported. Before the
        /// publication of the notifier the copy keeps every field, so the capabilities the notifier is
        /// published with select them. The fields of the capabilities the notifier has when the event is
        /// reported are read from the event itself. They are all that is known later of an event that is no
        /// <see cref="NodeState"/>, no <see cref="InstanceStateSnapshot"/> and not
        /// <see cref="ICloneable"/>, or that fails to copy itself.
        /// An event that cannot be captured is dropped, which does not fail its source.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public void Enqueue(
            ISystemContext context,
            NodeState notifier,
            IFilterTarget eventInstance)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (notifier == null)
            {
                throw new ArgumentNullException(nameof(notifier));
            }
            if (eventInstance == null)
            {
                throw new ArgumentNullException(nameof(eventInstance));
            }
            if (Volatile.Read(ref m_disposed) != 0)
            {
                return;
            }
            if (m_consumer.IsFaulted)
            {
                Interlocked.Increment(ref m_droppedEvents);
                m_logger.HistorianEventCaptureUnavailable(
                    m_consumer.Exception?.InnerException ??
                    m_consumer.Exception!,
                    notifier.NodeId);
                return;
            }

            HistorianEventRecord? record = null;
            ReportedEvent? reported = null;
            if (m_published is { IsCompleted: false })
            {
                if (!TryCopyEvent(context, notifier, eventInstance, out IFilterTarget? copy))
                {
                    return;
                }
                reported = new ReportedEvent(copy, m_timeProvider.GetUtcNow().UtcDateTime);
            }
            else if (!TryCreateRecord(
                m_captured,
                (context as ServerSystemContext)?.OperationContext,
                notifier,
                eventInstance,
                reportedAt: null,
                out record))
            {
                return;
            }
            if (!m_channel.Writer.TryWrite(
                new CaptureEvent(notifier, record, reported)))
            {
                Interlocked.Increment(ref m_droppedEvents);
                m_logger.HistorianEventCaptureQueueClosed(
                    notifier.NodeId);
            }
        }

        /// <summary>
        /// Closes the capture queue and waits for pending events to drain within the shutdown deadline.
        /// </summary>
        /// <remarks>
        /// A timeout cancels capture and is surfaced to the caller. Token resources remain alive
        /// until an in-flight provider completes; its eventual failure is still observed.
        /// </remarks>
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource<bool> completion;
            bool ownsDisposal = false;
            lock (m_disposalLock)
            {
                if (m_disposalFinished is null)
                {
                    if (Interlocked.Exchange(ref m_disposed, 1) != 0)
                    {
                        return default;
                    }
                    m_disposalFinished = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    ownsDisposal = true;
                }
                completion = m_disposalFinished;
            }
            return ownsDisposal
                ? DisposeCoreAsync(completion)
                : new ValueTask(completion.Task);
        }

        /// <summary>
        /// Closes event capture and joins the common consumer disposal protocol.
        /// </summary>
        private ValueTask DisposeCoreAsync(TaskCompletionSource<bool> completion)
        {
            m_closing.TrySetResult(true);
            return HistorianCaptureSink.CompleteDisposalAsync(
                m_channel.Writer, m_consumer, m_shutdownCts, m_timeProvider, completion,
                m_logger.HistorianEventCaptureConsumerDidNotDrain,
                m_cleanupStarted);
        }

        /// <summary>
        /// Copies an event the source can change before the capabilities that select its fields are known.
        /// </summary>
        private bool TryCopyEvent(
            ISystemContext context,
            NodeState notifier,
            IFilterTarget eventInstance,
            [NotNullWhen(true)] out IFilterTarget? copy)
        {
            try
            {
                if (eventInstance is InstanceStateSnapshot snapshot)
                {
                    copy = snapshot.Copy();
                    return true;
                }
                CapturedEvents captured = m_captured.ForAnyPublication();
                OperationContext? operationContext = (context as ServerSystemContext)?.OperationContext;
                copy = CloneEvent(notifier, eventInstance) is { } clone
                    ? new EventCopy(clone, ReadFields(captured, CreateFilterContext(operationContext), eventInstance))
                    : new HistorianEventFilterTarget(
                        CreateRecord(captured, operationContext, notifier, eventInstance, reportedAt: null));
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                RejectEvent(notifier, exception);
                copy = null;
                return false;
            }
        }

        /// <summary>
        /// Clones an event, or returns null when it cannot be cloned.
        /// </summary>
        private IFilterTarget? CloneEvent(NodeState notifier, IFilterTarget eventInstance)
        {
            try
            {
                return (eventInstance as ICloneable)?.Clone() as IFilterTarget;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                m_logger.HistorianEventCaptureCopyFailed(exception, notifier.NodeId);
                return null;
            }
        }

        /// <summary>
        /// Counts and logs an event that is dropped because the capture cannot read it, or because it is not
        /// valid for the history of the notifier.
        /// </summary>
        private void RejectEvent(NodeState notifier, Exception exception)
        {
            Interlocked.Increment(ref m_droppedEvents);
            m_logger.HistorianEventCaptureSnapshotRejected(exception, notifier.NodeId);
        }

        /// <summary>
        /// Creates the record of an event, or reports that the event is dropped. An event can fail with any
        /// exception, which must neither reach its source nor end the capture.
        /// </summary>
        private bool TryCreateRecord(
            CapturedEvents captured,
            OperationContext? operationContext,
            NodeState notifier,
            IFilterTarget eventInstance,
            DateTimeUtc? reportedAt,
            [NotNullWhen(true)] out HistorianEventRecord? record)
        {
            try
            {
                record = CreateRecord(captured, operationContext, notifier, eventInstance, reportedAt);
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                RejectEvent(notifier, exception);
                record = null;
                return false;
            }
        }

        private HistorianEventRecord CreateRecord(
            CapturedEvents captured,
            OperationContext? operationContext,
            NodeState notifier,
            IFilterTarget eventInstance,
            DateTimeUtc? reportedAt)
        {
            FilterContext filterContext = CreateFilterContext(operationContext);
            Dictionary<HistorianEventFieldKey, Variant> qualifiedFields = ReadFields(
                captured, filterContext, eventInstance);
            var fields = new Dictionary<string, Variant>(
                StringComparer.Ordinal);
            for (int i = 0; i < captured.Fields.Count; i++)
            {
                SimpleAttributeOperand operand = captured.Fields[i];
                fields[HistorianEventFieldKey.BuildPath(operand.BrowsePath)] =
                    qualifiedFields[HistorianEventFieldKey.FromOperand(operand)];
            }

            ByteString eventId = TryGetCanonicalField(
                qualifiedFields,
                BrowseNames.EventId,
                out Variant eventIdValue) &&
                eventIdValue.TryGetValue(out ByteString id) &&
                !id.IsEmpty
                ? id
                : ByteString.From(Guid.NewGuid().ToByteArray());
            NodeId eventType = ResolveEventType(
                captured.EventTypes,
                filterContext,
                eventInstance,
                qualifiedFields);
            DateTimeUtc eventTime = TryGetCanonicalField(
                qualifiedFields,
                BrowseNames.Time,
                out Variant timeValue) &&
                timeValue.TryGetValue(out DateTimeUtc timestamp) &&
                timestamp != DateTimeUtc.MinValue
                ? timestamp
                : reportedAt ?? m_timeProvider.GetUtcNow().UtcDateTime;
            NodeId sourceNode = TryGetCanonicalField(
                qualifiedFields,
                BrowseNames.SourceNode,
                out Variant sourceNodeValue) &&
                sourceNodeValue.TryGetValue(out NodeId source) &&
                !source.IsNull
                ? source
                : notifier.NodeId;

            SetCanonicalField(
                fields,
                qualifiedFields,
                BrowseNames.EventId,
                new Variant(eventId));
            SetCanonicalField(
                fields,
                qualifiedFields,
                BrowseNames.EventType,
                new Variant(eventType));
            SetCanonicalField(
                fields,
                qualifiedFields,
                BrowseNames.Time,
                new Variant(eventTime));
            SetCanonicalField(
                fields,
                qualifiedFields,
                BrowseNames.SourceNode,
                new Variant(sourceNode));

            return new HistorianEventRecord(
                eventId,
                eventType,
                eventTime,
                fields.ToArrayOf())
            {
                QualifiedFields = qualifiedFields.ToArrayOf()
            };
        }

        private FilterContext CreateFilterContext(OperationContext? operationContext)
        {
            return new FilterContext(
                m_server.NamespaceUris,
                m_server.TypeTree,
                operationContext,
                m_server.Telemetry);
        }

        /// <summary>
        /// Reads the fields to capture from an event. The source can change what it returned, so the values
        /// are copies.
        /// </summary>
        /// <exception cref="ServiceResultException">The index range of a field is not valid.</exception>
        private static Dictionary<HistorianEventFieldKey, Variant> ReadFields(
            CapturedEvents captured,
            FilterContext filterContext,
            IFilterTarget eventInstance)
        {
            var fields = new Dictionary<HistorianEventFieldKey, Variant>();
            for (int i = 0; i < captured.Fields.Count; i++)
            {
                SimpleAttributeOperand operand = captured.Fields[i];
                ServiceResult validation = NumericRange.Validate(
                    operand.IndexRange ?? string.Empty,
                    out NumericRange indexRange);
                if (ServiceResult.IsBad(validation))
                {
                    throw new ServiceResultException(validation);
                }
                fields[HistorianEventFieldKey.FromOperand(operand)] = eventInstance.GetAttributeValue(
                    filterContext,
                    operand.TypeDefinitionId,
                    operand.BrowsePath,
                    operand.AttributeId,
                    indexRange).Copy();
            }
            return fields;
        }

        private async Task ConsumeAsync(Task<bool>? published, CancellationToken cancellationToken)
        {
            try
            {
                if (!await HistorianCaptureSink.WaitForPublicationAsync(published, m_closing.Task)
                    .ConfigureAwait(false))
                {
                    m_channel.Writer.TryComplete();
                    return;
                }
                while (await m_channel.Reader.WaitToReadAsync(
                    cancellationToken).ConfigureAwait(false))
                {
                    Dictionary<NodeId, EventBatch> batch =
                        await CollectBatchAsync(
                            cancellationToken).ConfigureAwait(false);
                    foreach (EventBatch events in batch.Values)
                    {
                        try
                        {
                            await FlushAsync(
                                events,
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                            when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            Interlocked.Add(
                                ref m_droppedEvents,
                                events.Events.Count);
                            m_logger.HistorianEventCaptureFlushFailed(
                                exception,
                                events.Notifier.NodeId,
                                events.Events.Count);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                m_logger.HistorianEventCaptureConsumerTerminated(exception);
                throw;
            }
        }

        private async ValueTask<Dictionary<NodeId, EventBatch>>
            CollectBatchAsync(CancellationToken cancellationToken)
        {
            var batch = new Dictionary<NodeId, EventBatch>();
            int total = 0;
            while (total < m_options.BatchTarget &&
                m_channel.Reader.TryRead(out CaptureEvent captured))
            {
                AppendToBatch(batch, captured);
                total++;
            }
            if (total >= m_options.BatchTarget)
            {
                return batch;
            }

            using CancellationTokenSource timeout = m_timeProvider
                .CreateCancellationTokenSource(m_options.BatchWindow);
            using var window = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token);
            try
            {
                while (total < m_options.BatchTarget &&
                    await m_channel.Reader.WaitToReadAsync(
                        window.Token).ConfigureAwait(false))
                {
                    while (total < m_options.BatchTarget &&
                        m_channel.Reader.TryRead(
                            out CaptureEvent captured))
                    {
                        AppendToBatch(batch, captured);
                        total++;
                    }
                }
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested)
            {
            }
            return batch;
        }

        private async ValueTask FlushAsync(
            EventBatch batch,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var operationContext = new OperationContext(
                new RequestHeader(),
                null,
                RequestType.HistoryUpdate,
                RequestLifetime.None);
            var systemContext = new ServerSystemContext(
                m_server,
                operationContext);
            var historianContext = new HistorianOperationContext(
                systemContext,
                operationContext,
                batch.Notifier,
                HistoryUpdateType.Update);
            HistorianUpdateOutcome<HistorianEventRecord> outcome =
                await m_provider.UpdateEventsAsync(
                    historianContext,
                    batch.Notifier.NodeId,
                    batch.Events,
                    cancellationToken).ConfigureAwait(false);
            if (outcome.OperationResults.Count != batch.Events.Count)
            {
                throw new ServiceResultException(
                    StatusCodes.BadUnexpectedError,
                    "The event historian returned a mismatched operation count.");
            }
            int rejected = 0;
            StatusCode firstRejection = StatusCodes.Good;
            for (int i = 0; i < outcome.OperationResults.Count; i++)
            {
                if (StatusCode.IsBad(outcome.OperationResults[i]))
                {
                    if (rejected == 0)
                    {
                        firstRejection = outcome.OperationResults[i];
                    }
                    rejected++;
                }
            }
            if (rejected > 0)
            {
                Interlocked.Add(ref m_rejectedEvents, rejected);
                m_logger.HistorianEventCaptureRejected(
                    batch.Notifier.NodeId,
                    rejected,
                    firstRejection);
            }
        }

        private NodeId ResolveEventType(
            ArrayOf<NodeId> eventTypes,
            IFilterContext context,
            IFilterTarget eventInstance,
            IReadOnlyDictionary<HistorianEventFieldKey, Variant> fields)
        {
            NodeId eventType = NodeId.Null;
            if (TryGetCanonicalField(
                    fields,
                    BrowseNames.EventType,
                    out Variant eventTypeValue))
            {
                _ = eventTypeValue.TryGetValue(out eventType);
            }
            if (eventType.IsNull)
            {
                for (int i = 0; i < eventTypes.Count; i++)
                {
                    NodeId candidate = eventTypes[i];
                    if (!candidate.IsNull &&
                        eventInstance.IsTypeOf(context, candidate))
                    {
                        eventType = candidate;
                        break;
                    }
                }
            }
            if (eventType.IsNull &&
                eventInstance.IsTypeOf(
                    context,
                    ObjectTypeIds.BaseEventType))
            {
                eventType = ObjectTypeIds.BaseEventType;
            }
            if (eventType.IsNull ||
                !IsSupportedEventType(eventTypes, eventType))
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeDefinitionInvalid,
                    "The reported event type is not configured for history.");
            }
            return eventType;
        }

        private bool IsSupportedEventType(ArrayOf<NodeId> eventTypes, NodeId eventType)
        {
            if (eventTypes.IsEmpty)
            {
                return true;
            }
            for (int i = 0; i < eventTypes.Count; i++)
            {
                NodeId supported = eventTypes[i];
                if (eventType == supported ||
                    m_server.TypeTree.IsTypeOf(eventType, supported))
                {
                    return true;
                }
            }
            return false;
        }

        private void OnEventDropped(CaptureEvent captured)
        {
            Interlocked.Increment(ref m_droppedEvents);
            m_logger.HistorianEventCaptureDropped(
                captured.Notifier.NodeId,
                m_options.FullMode);
        }

        private void AppendToBatch(
            Dictionary<NodeId, EventBatch> batch,
            CaptureEvent captured)
        {
            HistorianEventRecord? record = captured.Record;
            if (captured.Reported is { } reported &&
                !TryCreateRecord(
                    m_captured, null, captured.Notifier, reported.Event, reported.ReportedAt, out record))
            {
                return;
            }
            if (!batch.TryGetValue(
                captured.Notifier.NodeId,
                out EventBatch? events))
            {
                events = new EventBatch(captured.Notifier);
                batch[captured.Notifier.NodeId] = events;
            }
            events.Events.Add(record!);
        }

        private static ArrayOf<SimpleAttributeOperand> BuildCaptureFields(
            ArrayOf<SimpleAttributeOperand> configured,
            ArrayOf<SimpleAttributeOperand> mandatory)
        {
            var fields = new List<SimpleAttributeOperand>();
            for (int i = 0; i < s_baseEventFields.Count; i++)
            {
                fields.Add(s_baseEventFields[i]);
            }
            AddCaptureFields(fields, configured, nameof(configured));
            AddCaptureFields(fields, mandatory, nameof(mandatory));
            return fields.ToArrayOf();
        }

        private static void AddCaptureFields(
            List<SimpleAttributeOperand> fields,
            ArrayOf<SimpleAttributeOperand> configured,
            string parameterName)
        {
            for (int i = 0; i < configured.Count; i++)
            {
                SimpleAttributeOperand operand = configured[i] ??
                    throw new ArgumentException(
                        "Event capture fields cannot contain null operands.",
                        parameterName);
                if (!ContainsOperand(fields, operand))
                {
                    fields.Add(operand);
                }
            }
        }

        private static bool ContainsOperand(
            List<SimpleAttributeOperand> fields,
            SimpleAttributeOperand candidate)
        {
            var candidateKey =
                HistorianEventFieldKey.FromOperand(candidate);
            for (int i = 0; i < fields.Count; i++)
            {
                var existingKey =
                    HistorianEventFieldKey.FromOperand(fields[i]);
                if (existingKey.TypeDefinitionId ==
                        candidateKey.TypeDefinitionId &&
                    existingKey.AttributeId == candidateKey.AttributeId &&
                    string.Equals(
                        existingKey.IndexRange,
                        candidateKey.IndexRange,
                        StringComparison.Ordinal) &&
                    PathsEqual(
                        existingKey.BrowsePath,
                        candidateKey.BrowsePath))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool PathsEqual(
            ArrayOf<QualifiedName> left,
            ArrayOf<QualifiedName> right)
        {
            if (left.Count != right.Count)
            {
                return false;
            }
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i] != right[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryGetCanonicalField(
            IReadOnlyDictionary<HistorianEventFieldKey, Variant> fields,
            string browseName,
            out Variant value)
        {
            return fields.TryGetValue(
                CreateBaseEventFieldKey(browseName),
                out value);
        }

        private static void SetCanonicalField(
            Dictionary<string, Variant> fields,
            Dictionary<HistorianEventFieldKey, Variant> qualifiedFields,
            string browseName,
            Variant value)
        {
            fields[browseName] = value;
            qualifiedFields[CreateBaseEventFieldKey(browseName)] = value;
        }

        private static HistorianEventFieldKey CreateBaseEventFieldKey(
            string browseName)
        {
            return new HistorianEventFieldKey(
                ObjectTypeIds.BaseEventType,
                [new QualifiedName(browseName)],
                Attributes.Value,
                null);
        }

        private static SimpleAttributeOperand CreateBaseEventField(
            string browseName)
        {
            return new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = [new QualifiedName(browseName)],
                AttributeId = Attributes.Value
            };
        }

        private static readonly ArrayOf<SimpleAttributeOperand>
            s_baseEventFields =
        [
            CreateBaseEventField(BrowseNames.EventId),
            CreateBaseEventField(BrowseNames.EventType),
            CreateBaseEventField(BrowseNames.SourceNode),
            CreateBaseEventField(BrowseNames.SourceName),
            CreateBaseEventField(BrowseNames.Time),
            CreateBaseEventField(BrowseNames.ReceiveTime),
            CreateBaseEventField(BrowseNames.LocalTime),
            CreateBaseEventField(BrowseNames.Message),
            CreateBaseEventField(BrowseNames.Severity)
        ];

        private readonly IServerInternal m_server;
        private readonly IHistorianEventProvider m_provider;
        private readonly HistorianCaptureOptions m_options;
        private readonly TimeProvider m_timeProvider;
        private readonly ILogger m_logger;
        private volatile CapturedEvents m_captured;
        private readonly Channel<CaptureEvent> m_channel;
        private readonly CancellationTokenSource m_shutdownCts;
        private readonly Task m_consumer;
        private readonly Action<Task>? m_cleanupStarted;
        private readonly Task<bool>? m_published;
        private readonly TaskCompletionSource<bool> m_closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock m_disposalLock = new();
        private TaskCompletionSource<bool>? m_disposalFinished;
        private long m_droppedEvents;
        private long m_rejectedEvents;
        private int m_disposed;

        /// <summary>
        /// The types and the fields of the events to capture.
        /// </summary>
        private sealed class CapturedEvents
        {
            public CapturedEvents(HistorianNodeCapabilities capabilities)
                : this(
                    capabilities.EventTypes,
                    BuildCaptureFields(capabilities.EventFields, capabilities.MandatoryEventFields))
            {
            }

            private CapturedEvents(ArrayOf<NodeId> eventTypes, ArrayOf<SimpleAttributeOperand> fields)
            {
                EventTypes = eventTypes;
                Fields = fields;
            }

            public ArrayOf<NodeId> EventTypes { get; }

            public ArrayOf<SimpleAttributeOperand> Fields { get; }

            /// <summary>
            /// The whole values of the same fields, of the events of every type. The capabilities of the
            /// publication select the types and the index ranges.
            /// </summary>
            public CapturedEvents ForAnyPublication()
            {
                return new CapturedEvents([], Fields.ConvertAll(static field => new SimpleAttributeOperand
                {
                    TypeDefinitionId = field.TypeDefinitionId,
                    BrowsePath = field.BrowsePath,
                    AttributeId = field.AttributeId
                }));
            }
        }

        /// <summary>
        /// A queued event: its record, or the event itself when it was reported before the publication.
        /// </summary>
        private readonly record struct CaptureEvent(
            NodeState Notifier,
            HistorianEventRecord? Record,
            ReportedEvent? Reported);

        /// <summary>
        /// An event whose types and fields to record are not known before the publication.
        /// </summary>
        private sealed record ReportedEvent(IFilterTarget Event, DateTimeUtc ReportedAt);

        /// <summary>
        /// The clone of an event with the fields that were known when it was reported. A clone does not keep
        /// every value: the class of the event can have members it does not copy.
        /// </summary>
        /// <param name="clone">
        /// Returns the fields that only later capabilities select, and those the event had no value for: the
        /// type tree can have been without the types of the node manager that is not published yet.
        /// </param>
        /// <param name="fields">The whole values of the fields that were read from the event.</param>
        private sealed class EventCopy(
            IFilterTarget clone,
            Dictionary<HistorianEventFieldKey, Variant> fields) : IFilterTarget
        {
            /// <inheritdoc/>
            public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
            {
                return clone.IsTypeOf(context, typeDefinitionId);
            }

            /// <inheritdoc/>
            public Variant GetAttributeValue(
                IFilterContext context,
                NodeId typeDefinitionId,
                ArrayOf<QualifiedName> relativePath,
                uint attributeId,
                NumericRange indexRange)
            {
                if (!fields.TryGetValue(
                        new HistorianEventFieldKey(typeDefinitionId, relativePath, attributeId, null),
                        out Variant value) ||
                    value.IsNull)
                {
                    return clone.GetAttributeValue(
                        context, typeDefinitionId, relativePath, attributeId, indexRange);
                }
                return indexRange.IsNull || !StatusCode.IsBad(indexRange.ApplyRange(ref value)) ? value : default;
            }
        }

        private sealed class EventBatch
        {
            public EventBatch(NodeState notifier)
            {
                Notifier = notifier;
            }

            public NodeState Notifier { get; }

            public List<HistorianEventRecord> Events { get; } = [];
        }
    }

    /// <summary>
    /// Defines log messages for event capture failures, dropped events, and provider rejections.
    /// </summary>
    internal static partial class HistorianEventCaptureLog
    {
        /// <summary>
        /// Logs an exception that unexpectedly terminated the event capture consumer.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 0,
            Level = LogLevel.Error,
            Message = "The historian event capture consumer terminated unexpectedly.")]
        public static partial void HistorianEventCaptureConsumerTerminated(
            this ILogger logger,
            Exception exception);

        /// <summary>
        /// Logs an event dropped under the capture queue's configured full mode.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 1,
            Level = LogLevel.Warning,
            Message = "The historian event capture queue dropped an event for {NodeId} using {FullMode}.")]
        public static partial void HistorianEventCaptureDropped(
            this ILogger logger,
            NodeId nodeId,
            CaptureFullMode fullMode);

        /// <summary>
        /// Logs that the event capture consumer exceeded its five-second shutdown drain deadline.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 2,
            Level = LogLevel.Error,
            Message = "The historian event capture consumer did not drain within five seconds.")]
        public static partial void HistorianEventCaptureConsumerDidNotDrain(
            this ILogger logger);

        /// <summary>
        /// Logs an event dropped because the capture consumer is unavailable.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 3,
            Level = LogLevel.Error,
            Message = "The historian event capture consumer is unavailable; dropping the event for {NodeId}.")]
        public static partial void HistorianEventCaptureUnavailable(
            this ILogger logger,
            Exception exception,
            NodeId nodeId);

        /// <summary>
        /// Logs an event dropped because the capture queue is closed.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 4,
            Level = LogLevel.Warning,
            Message = "The historian event capture queue is closed; dropping the event for {NodeId}.")]
        public static partial void HistorianEventCaptureQueueClosed(
            this ILogger logger,
            NodeId nodeId);

        /// <summary>
        /// Logs the count and first status code of events rejected by the historian provider.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 5,
            Level = LogLevel.Warning,
            Message = "The event historian rejected {Count} reported event(s) for {NodeId}; " +
                "first status {StatusCode}.")]
        public static partial void HistorianEventCaptureRejected(
            this ILogger logger,
            NodeId nodeId,
            int count,
            StatusCode statusCode);

        /// <summary>
        /// Logs a reported event rejected while creating its historical snapshot.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 6,
            Level = LogLevel.Warning,
            Message = "The reported event for {NodeId} is not valid for historical capture and was dropped.")]
        public static partial void HistorianEventCaptureSnapshotRejected(
            this ILogger logger,
            Exception exception,
            NodeId nodeId);

        /// <summary>
        /// Logs a reported event that failed to copy itself before the publication of its notifier.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 8,
            Level = LogLevel.Warning,
            Message = "The reported event for {NodeId} cannot be copied; only the fields that are known already are captured.")]
        public static partial void HistorianEventCaptureCopyFailed(
            this ILogger logger,
            Exception exception,
            NodeId nodeId);

        /// <summary>
        /// Logs an event batch dropped after a historian provider failure.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.HistorianEventCapture + 7,
            Level = LogLevel.Warning,
            Message = "The historian event capture flush for {NodeId} failed; {Count} event(s) were dropped.")]
        public static partial void HistorianEventCaptureFlushFailed(
            this ILogger logger,
            Exception exception,
            NodeId nodeId,
            int count);
    }
}
