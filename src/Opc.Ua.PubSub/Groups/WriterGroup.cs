// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.PubSub.DataSets;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Redundancy;
using Opc.Ua.PubSub.Scheduling;
using Opc.Ua.PubSub.StateMachine;
using JsonDataSetMessageV2 = Opc.Ua.PubSub.Encoding.Json.JsonDataSetMessage;
using JsonNetworkMessageV2 = Opc.Ua.PubSub.Encoding.Json.JsonNetworkMessage;
using UadpDataSetMessageV2 = Opc.Ua.PubSub.Encoding.Uadp.UadpDataSetMessage;
using UadpNetworkMessageV2 = Opc.Ua.PubSub.Encoding.Uadp.UadpNetworkMessage;

namespace Opc.Ua.PubSub.Groups
{
    /// <summary>
    /// Default sealed <see cref="IWriterGroup"/> implementation. Owns
    /// the publishing schedule, the <see cref="DataSetWriter"/>s, and
    /// the per-writer KeyFrame / DeltaFrame / KeepAlive tracking state.
    /// </summary>
    /// <remarks>
    /// Implements the WriterGroup contract from
    /// <see href="https://reference.opcfoundation.org/specs/OPC-10000-14/v1.05.06/6.2.6">
    /// Part 14 §6.2.6 WriterGroup</see> and the publishing cadence model
    /// of
    /// <see href="https://reference.opcfoundation.org/specs/OPC-10000-14/v1.05.06/6.4.1">
    /// Part 14 §6.4.1 Periodic publishing</see>.
    /// </remarks>
    public sealed class WriterGroup : IWriterGroup, IAsyncDisposable
    {
        private readonly ArrayOf<DataSetWriter> m_writers;
        private readonly Dictionary<ushort, DataSetWriter> m_writersById;
        private readonly IPubSubScheduler m_scheduler;
        private readonly ILogger<WriterGroup> m_logger;
        private readonly TimeProvider m_timeProvider;
        private readonly Dictionary<ushort, WriterRuntimeState> m_writerState;
        private readonly Dictionary<ushort, EventDataSetWriter> m_eventWriters;
        private readonly Lock m_gate = new();

        /// <summary>
        /// Serializes PublishOnceAsync so that a NetworkMessage's SequenceNumber
        /// (assigned in BuildNetworkMessage) and the SequenceNumbers reserved for
        /// the chunk NetworkMessages it is split into during the send form one
        /// consecutive block a receiver's replay detection accepts (Part 14
        /// §7.2.3). Without it, a concurrent publish could consume numbers in
        /// between the two reservations.
        /// </summary>
        private readonly SemaphoreSlim m_publishLock = new(1, 1);
        private IPubSubActivationCoordinator m_activationCoordinator = AlwaysActiveCoordinator.Instance;
        private IPubSubActivationFenceProvider? m_activationFences;
        private IPubSubWriterCheckpointStore m_checkpointStore = NullPubSubWriterCheckpointStore.Instance;
        private string m_componentId = string.Empty;
        private bool m_roleChangedSubscribed;
        private IAsyncDisposable? m_schedule;
        private long m_lastPublishedTicks;
        private long m_lastCheckpointTicks;
        private int m_restorePending;
        private bool m_disposed;
        private const uint kSequenceRestoreMargin = 1000;
        private static readonly TimeSpan kCheckpointInterval = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Initializes a new <see cref="WriterGroup"/>.
        /// </summary>
        /// <param name="configuration">Configured writer group.</param>
        /// <param name="writers">Writers in the group.</param>
        /// <param name="schedule">Publishing cadence.</param>
        /// <param name="scheduler">Scheduler used to drive the publish loop.</param>
        /// <param name="telemetry">Telemetry context.</param>
        /// <param name="timeProvider">Clock.</param>
        /// <param name="activationCoordinator">Optional high-availability activation coordinator.</param>
        /// <param name="componentId">Deterministic redundancy component id.</param>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="configuration"/> is <see langword="null"/>;
        /// <paramref name="scheduler"/> is <see langword="null"/>;
        /// <paramref name="timeProvider"/> is <see langword="null"/>.
        /// </exception>
        public WriterGroup(
            WriterGroupDataType configuration,
            ArrayOf<DataSetWriter> writers,
            PubSubSchedule schedule,
            IPubSubScheduler scheduler,
            ITelemetryContext telemetry,
            TimeProvider timeProvider,
            IPubSubActivationCoordinator? activationCoordinator = null,
            string? componentId = null)
        {
            if (configuration is null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            if (scheduler is null)
            {
                throw new ArgumentNullException(nameof(scheduler));
            }
            if (timeProvider is null)
            {
                throw new ArgumentNullException(nameof(timeProvider));
            }
            Configuration = configuration;
            m_writers = writers;
            DataSetWriters = writers.ToArrayOf<DataSetWriter, IDataSetWriter>(static writer => writer);
            Schedule = schedule;
            m_scheduler = scheduler;
            m_timeProvider = timeProvider;
            WriterGroupId = configuration.WriterGroupId;
            Name = configuration.Name ?? string.Empty;
            ConfigureActivationCoordinator(
                componentId ?? $"pubsub:writergroup:{Name}",
                activationCoordinator);
            m_logger = telemetry.CreateLogger<WriterGroup>();
            State = new PubSubStateMachine(
                string.IsNullOrEmpty(Name) ? $"group-{WriterGroupId}" : Name,
                PubSubComponentKind.WriterGroup,
                m_logger);
            foreach (DataSetWriter writer in m_writers)
            {
                State.AttachChild(writer.State);
            }
            m_writerState = new Dictionary<ushort, WriterRuntimeState>(m_writers.Count);
            m_writersById = new Dictionary<ushort, DataSetWriter>(m_writers.Count);
            foreach (DataSetWriter writer in m_writers)
            {
                m_writersById[writer.DataSetWriterId] = writer;
                m_writerState[writer.DataSetWriterId] = new WriterRuntimeState();
            }
            //
            // A writer whose dataset publishes events emits one message per
            // occurrence rather than one per cycle, so it is driven by the
            // event writer of Part 14 §6.2.4 instead of the state-sampling
            // path.
            //
            m_eventWriters = new Dictionary<ushort, EventDataSetWriter>();
            foreach (DataSetWriter writer in m_writers)
            {
                if (writer.PublishedDataSet is EventPublishedDataSet eventDataSet)
                {
                    m_eventWriters[writer.DataSetWriterId] = new EventDataSetWriter(
                        writer.Configuration, eventDataSet, timeProvider,
                        GetEncodingProfile(), telemetry);
                }
            }
            m_lastPublishedTicks = timeProvider.GetTimestamp();
            m_lastCheckpointTicks = m_lastPublishedTicks;
        }

        /// <inheritdoc/>
        public ushort WriterGroupId { get; }

        /// <inheritdoc/>
        public string Name { get; }

        /// <inheritdoc/>
        public ArrayOf<IDataSetWriter> DataSetWriters { get; }

        /// <inheritdoc/>
        public PubSubSchedule Schedule { get; }

        /// <inheritdoc/>
        public WriterGroupDataType Configuration { get; }

        /// <inheritdoc/>
        public PubSubStateMachine State { get; }

        /// <summary>
        /// Hook the runtime registers so that <see cref="PublishOnceAsync"/>
        /// can hand network messages to the parent connection's transport.
        /// </summary>
        public Func<PubSubNetworkMessage, CancellationToken, ValueTask>? PublishSink { get; set; }

        /// <summary>
        /// Gets the component identity used by the activation coordinator.
        /// </summary>
        internal string ActivationComponentId => m_componentId;

        /// <summary>
        /// Reserves <paramref name="count"/> consecutive NetworkMessage
        /// SequenceNumbers from the group counter, e.g. for the additional
        /// chunk NetworkMessages a NetworkMessage is split into, which each
        /// need their own SequenceNumber (Part 14 §7.2.3, Table 154).
        /// </summary>
        /// <param name="count">Number of SequenceNumbers to reserve.</param>
        /// <returns>The first reserved SequenceNumber.</returns>
        internal ushort ReserveNetworkSequenceNumbers(int count)
        {
            int last = Interlocked.Add(ref m_networkSequenceNumber, count);
            return unchecked((ushort)(last - count + 1));
        }

        /// <summary>
        /// Reserves <paramref name="count"/> consecutive NetworkMessageNumbers
        /// of the current PublishingInterval, e.g. for the additional
        /// NetworkMessages a NetworkMessage is split or chunked into, so every
        /// NetworkMessage of the interval keeps a unique number (Part 14
        /// §6.3.1.3.4).
        /// </summary>
        /// <param name="count">Number of NetworkMessageNumbers to reserve.</param>
        /// <returns>The first reserved NetworkMessageNumber.</returns>
        /// <exception cref="ServiceResultException">The PublishingInterval has
        /// no NetworkMessageNumbers left.</exception>
        internal ushort ReserveNetworkMessageNumbers(int count)
        {
            int last = Interlocked.Add(ref m_networkMessageNumber, count);
            CheckNetworkMessageNumber(last);
            return unchecked((ushort)(last - count + 1));
        }

        /// <summary>
        /// Takes the NetworkMessageNumber of the next NetworkMessage of the
        /// current PublishingInterval: the number configured for its writers
        /// when it is still free, otherwise the next unused number.
        /// </summary>
        private ushort TakeNetworkMessageNumber(ushort requested)
        {
            int number = Math.Max(Volatile.Read(ref m_networkMessageNumber) + 1, requested);
            Volatile.Write(ref m_networkMessageNumber, number);
            CheckNetworkMessageNumber(number);
            return unchecked((ushort)number);
        }

        /// <summary>
        /// Rejects a NetworkMessage whose NetworkMessageNumber does not fit the
        /// UInt16 field: a wrapped number would be the invalid 0 or repeat a
        /// number of the same PublishingInterval. A group that does not send the
        /// NetworkMessageNumber has no such limit.
        /// </summary>
        private void CheckNetworkMessageNumber(int number)
        {
            if (number > ushort.MaxValue && m_sendsNetworkMessageNumber)
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "The WriterGroup exceeds the NetworkMessageNumber range of 65535 in one PublishingInterval.");
            }
        }

        /// <summary>
        /// Enables the writer group and starts its periodic publish loop.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async ValueTask EnableAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!State.TryEnable())
            {
                return;
            }
            foreach (DataSetWriter writer in m_writers)
            {
                _ = writer.State.TryEnable();
                _ = writer.State.TryMarkOperational();
            }
            if (State.TryMarkOperational())
            {
                _ = State.TryResumeCascade();
            }
            SubscribeRoleChanges();
            await ApplyActivationRoleAsync(cancellationToken).ConfigureAwait(false);
            m_schedule = await m_scheduler.ScheduleAsync(
                Schedule,
                PublishOnceAsync,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Disables the group and stops the publish loop.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async ValueTask DisableAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UnsubscribeRoleChanges();
            IAsyncDisposable? schedule;
            lock (m_gate)
            {
                schedule = m_schedule;
                m_schedule = null;
            }
            if (schedule is not null)
            {
                await schedule.DisposeAsync().ConfigureAwait(false);
            }
            _ = State.TryDisable();
        }

        /// <summary>
        /// Publishes one tick: samples each writer, builds a network
        /// message, and pushes it to the configured sink.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async ValueTask PublishOnceAsync(CancellationToken cancellationToken = default)
        {
            if (PublishSink is null)
            {
                return;
            }
            if (State.State != PubSubState.Operational)
            {
                return;
            }
            // Serialize per writer group so the message and its chunk
            // SequenceNumbers are reserved as one consecutive block.
            await m_publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                IPubSubActivationFenceProvider? fences = m_activationFences;
                string componentId = m_componentId;
                long fence = 0;
                if (fences is not null &&
                    (!fences.TryGetActiveFence(componentId, out fence) || fence <= 0))
                {
                    return;
                }

                if (Interlocked.Exchange(ref m_restorePending, 0) == 1)
                {
                    try
                    {
                        await RestoreSequenceNumbersAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        Interlocked.Exchange(ref m_restorePending, 1);
                        throw;
                    }
                }

                var dataSetMessages = new List<PubSubDataSetMessage>(m_writers.Count);
                for (int i = 0; i < m_writers.Count; i++)
                {
                    DataSetWriter writer = m_writers[i];
                    if (writer.State.State == PubSubState.Disabled)
                    {
                        continue;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (m_eventWriters.TryGetValue(writer.DataSetWriterId,
                        out EventDataSetWriter? eventWriter))
                    {
                        WriterRuntimeState runtime = m_writerState[writer.DataSetWriterId];
                        eventWriter.SequenceNumber = runtime.SequenceNumber;
                        //
                        // An event writer publishes one message per occurrence,
                        // so it contributes as many messages as events fired
                        // since the previous cycle rather than at most one.
                        //
                        ArrayOf<PubSubDataSetMessage> occurrences = await eventWriter
                            .BuildEventMessagesAsync(cancellationToken)
                            .ConfigureAwait(false);
                        runtime.SequenceNumber = eventWriter.SequenceNumber;
                        for (int occurrence = 0; occurrence < occurrences.Count; occurrence++)
                        {
                            PubSubDataSetMessage occurrenceMessage = occurrences[occurrence];
                            dataSetMessages.Add(BuildDataSetMessage(
                                writer, occurrenceMessage.SequenceNumber, occurrenceMessage.Timestamp,
                                occurrenceMessage.MetaDataVersion, occurrenceMessage.MessageType,
                                occurrenceMessage.Fields));
                        }
                        continue;
                    }
                    PubSubDataSetMessage? message = await BuildDataSetMessageAsync(
                        writer,
                        cancellationToken).ConfigureAwait(false);
                    if (message is not null)
                    {
                        dataSetMessages.Add(message);
                    }
                }
                if (dataSetMessages.Count == 0)
                {
                    if (!ShouldEmitKeepAlive())
                    {
                        return;
                    }
                    foreach (DataSetWriter writer in m_writers)
                    {
                        if (writer.State.State == PubSubState.Disabled)
                        {
                            continue;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        dataSetMessages.Add(BuildKeepAliveMessage(writer));
                    }
                    if (dataSetMessages.Count == 0)
                    {
                        return;
                    }
                }
                // NetworkMessageNumbers start at 1 in every PublishingInterval
                // (Part 14 §6.3.1.3.4).
                Volatile.Write(ref m_networkMessageNumber, 0);
                foreach ((ushort networkMessageNumber, List<PubSubDataSetMessage> messages)
                    in ArrangeNetworkMessages(dataSetMessages))
                {
                    PubSubNetworkMessage networkMessage = BuildNetworkMessage(messages, networkMessageNumber);
                    if (fences is not null && !HasFence(fences, componentId, fence))
                    {
                        return;
                    }

                    await PublishSink(networkMessage, cancellationToken)
                        .ConfigureAwait(false);
                }
                Interlocked.Exchange(ref m_lastPublishedTicks, m_timeProvider.GetTimestamp());
                long nowTicks = m_timeProvider.GetTimestamp();
                if (m_timeProvider.GetElapsedTime(m_lastCheckpointTicks, nowTicks) >= kCheckpointInterval &&
                    await CheckpointSequenceNumbersAsync(fences, componentId, fence, cancellationToken)
                        .ConfigureAwait(false))
                {
                    m_lastCheckpointTicks = nowTicks;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.WriterGroupPublishFailed(ex, Name);
            }
            finally
            {
                m_publishLock.Release();
            }
        }

        internal void ConfigureActivationCoordinator(
            string componentId,
            IPubSubActivationCoordinator? activationCoordinator,
            IPubSubActivationFenceProvider? activationFences = null)
        {
            if (string.IsNullOrEmpty(componentId))
            {
                throw new ArgumentException("componentId is required.", nameof(componentId));
            }

            IPubSubActivationCoordinator previous;
            bool unsubscribe;
            lock (m_gate)
            {
                previous = m_activationCoordinator;
                unsubscribe = m_roleChangedSubscribed;
                m_activationCoordinator = activationCoordinator ?? AlwaysActiveCoordinator.Instance;
                m_activationFences = activationFences ?? m_activationCoordinator as IPubSubActivationFenceProvider;
                m_componentId = componentId;
                m_roleChangedSubscribed = false;
            }
            if (unsubscribe)
            {
                previous.RoleChanged -= OnRoleChanged;
                SubscribeRoleChanges();
            }
        }

        internal void ConfigureWriterCheckpointStore(IPubSubWriterCheckpointStore? checkpointStore)
        {
            lock (m_gate)
            {
                m_checkpointStore = checkpointStore ?? NullPubSubWriterCheckpointStore.Instance;
            }
        }

        internal async ValueTask ApplyActivationRoleAsync(CancellationToken cancellationToken = default)
        {
            IPubSubActivationCoordinator coordinator;
            string componentId;
            lock (m_gate)
            {
                coordinator = m_activationCoordinator;
                componentId = m_componentId;
            }

            PubSubComponentRole role = await coordinator.GetRoleAsync(componentId, cancellationToken)
                .ConfigureAwait(false);
            ApplyActivationRole(role);
        }

        private void SubscribeRoleChanges()
        {
            IPubSubActivationCoordinator coordinator;
            lock (m_gate)
            {
                if (m_roleChangedSubscribed)
                {
                    return;
                }

                coordinator = m_activationCoordinator;
                m_roleChangedSubscribed = true;
            }
            coordinator.RoleChanged += OnRoleChanged;
        }

        private void UnsubscribeRoleChanges()
        {
            IPubSubActivationCoordinator coordinator;
            lock (m_gate)
            {
                if (!m_roleChangedSubscribed)
                {
                    return;
                }

                coordinator = m_activationCoordinator;
                m_roleChangedSubscribed = false;
            }
            coordinator.RoleChanged -= OnRoleChanged;
        }

        private void OnRoleChanged(object? sender, PubSubRoleChangedEventArgs e)
        {
            if (!string.Equals(e.ComponentId, m_componentId, StringComparison.Ordinal))
            {
                return;
            }

            ApplyActivationRole(e.Role);
        }

        private void ApplyActivationRole(PubSubComponentRole role)
        {
            if (role == PubSubComponentRole.Standby)
            {
                _ = State.TryPause(PubSubStateTransitionReason.ByParent);
                return;
            }

            Interlocked.Exchange(ref m_restorePending, 1);
            if (State.State == PubSubState.Paused)
            {
                _ = State.TryResume(PubSubStateTransitionReason.ByParent);
            }
            if (State.State == PubSubState.PreOperational)
            {
                _ = State.TryMarkOperational(PubSubStateTransitionReason.ByParent);
            }
            if (State.State == PubSubState.Operational)
            {
                _ = State.TryResumeCascade();
            }
        }

        private async ValueTask RestoreSequenceNumbersAsync(CancellationToken cancellationToken)
        {
            IPubSubWriterCheckpointStore store;
            string componentId;
            lock (m_gate)
            {
                store = m_checkpointStore;
                componentId = m_componentId;
            }

            foreach (KeyValuePair<ushort, WriterRuntimeState> entry in m_writerState)
            {
                uint? checkpoint = await store.GetSequenceNumberAsync(componentId, entry.Key, cancellationToken)
                    .ConfigureAwait(false);
                if (checkpoint is uint value)
                {
                    WriterRuntimeState runtime = entry.Value;
                    uint resumed = value + kSequenceRestoreMargin;
                    if (resumed > runtime.SequenceNumber)
                    {
                        runtime.SequenceNumber = resumed;
                    }
                    runtime.CyclesSinceKeyFrame = 0;
                    runtime.LastSnapshot = null;
                }
            }
        }

        private async ValueTask<bool> CheckpointSequenceNumbersAsync(
            IPubSubActivationFenceProvider? fences,
            string componentId,
            long fence,
            CancellationToken cancellationToken)
        {
            IPubSubWriterCheckpointStore store;
            lock (m_gate)
            {
                store = m_checkpointStore;
            }
            if (store is NullPubSubWriterCheckpointStore)
            {
                return true;
            }

            foreach (KeyValuePair<ushort, WriterRuntimeState> entry in m_writerState)
            {
                if (fences is not null)
                {
                    if (!HasFence(fences, componentId, fence))
                    {
                        return false;
                    }
                    await store.SetSequenceNumberAsync(
                        componentId, entry.Key, entry.Value.SequenceNumber, fence, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await store.SetSequenceNumberAsync(
                        componentId, entry.Key, entry.Value.SequenceNumber, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            return true;
        }

        private static bool HasFence(IPubSubActivationFenceProvider fences, string componentId, long fence)
        {
            return fences.TryGetActiveFence(componentId, out long current) && current == fence;
        }

        private async ValueTask<PubSubDataSetMessage?> BuildDataSetMessageAsync(
            DataSetWriter writer,
            CancellationToken cancellationToken)
        {
            WriterRuntimeState runtime = m_writerState[writer.DataSetWriterId];
            PublishedDataSetSnapshot snapshot;
            try
            {
                snapshot = await writer.PublishedDataSet
                    .SampleAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.SamplingFailed(ex, writer.Name);
                return null;
            }

            var now = DateTimeUtc.From(m_timeProvider.GetUtcNow());

            PubSubDataSetMessageType messageType;
            ArrayOf<DataSetField> fields;
            if (snapshot.MessageType is PubSubDataSetMessageType declared)
            {
                //
                // The source declared what its sample is. Its samples are
                // occurrences rather than successive states of the same fields,
                // so the delta derivation below cannot be applied to them and
                // the key-frame cadence is not the source's to observe.
                //
                if (snapshot.Fields.Count == 0)
                {
                    //
                    // Nothing occurred this cycle. This mirrors the empty-delta
                    // case below, and like it must not consume a sequence
                    // number: a receiver reads a gap in the sequence as a
                    // dropped message, so a writer that skipped a publish would
                    // look like a writer that lost one.
                    //
                    return null;
                }
                messageType = declared;
                fields = snapshot.Fields;
            }
            else if (writer.KeyFrameCount <= 1 ||
                runtime.LastSnapshot is null ||
                runtime.CyclesSinceKeyFrame >= writer.KeyFrameCount)
            {
                messageType = PubSubDataSetMessageType.KeyFrame;
                fields = snapshot.Fields;
                runtime.CyclesSinceKeyFrame = 0;
                runtime.LastSnapshot = snapshot;
            }
            else
            {
                DeadbandDescriptor[]? deadbands = GetDeadbandDescriptors(
                    writer.PublishedDataSet);
                var delta = new List<DataSetField>();
                ArrayOf<DataSetField> previous = runtime.LastSnapshot.Fields;
                int min = Math.Min(previous.Count, snapshot.Fields.Count);
                for (int i = 0; i < min; i++)
                {
                    DeadbandDescriptor descriptor = deadbands is not null && i < deadbands.Length
                        ? deadbands[i]
                        : default;
                    if (FieldChanged(previous[i], snapshot.Fields[i], descriptor))
                    {
                        delta.Add(snapshot.Fields[i]);
                    }
                }
                if (delta.Count == 0)
                {
                    runtime.CyclesSinceKeyFrame++;
                    runtime.LastSnapshot = snapshot;
                    return null;
                }
                messageType = PubSubDataSetMessageType.DeltaFrame;
                fields = delta;
                runtime.CyclesSinceKeyFrame++;
                runtime.LastSnapshot = snapshot;
            }

            uint sequenceNumber = ++runtime.SequenceNumber;
            return BuildDataSetMessage(writer, sequenceNumber, now, snapshot.MetaDataVersion, messageType, fields);
        }

        private PubSubDataSetMessage BuildDataSetMessage(
            DataSetWriter writer,
            uint sequenceNumber,
            DateTimeUtc timestamp,
            ConfigurationVersionDataType version,
            PubSubDataSetMessageType messageType,
            ArrayOf<DataSetField> fields)
        {
            ExtensionObject settings = writer.Configuration.MessageSettings;
            PubSubFieldEncoding fieldEncoding = (writer.FieldContentMask & DataSetFieldContentMask.RawData) != 0
                ? PubSubFieldEncoding.RawData
                : writer.FieldContentMask == DataSetFieldContentMask.None
                    ? PubSubFieldEncoding.Variant
                    : PubSubFieldEncoding.DataValue;
            if (string.Equals(GetEncodingProfile(), Profiles.PubSubMqttJsonTransport,
                StringComparison.Ordinal))
            {
                if (writer.FieldContentMask != DataSetFieldContentMask.None)
                {
                    DataSetField[]? encoded = null;
                    for (int index = 0; index < fields.Count; index++)
                    {
                        if (fields[index].Encoding != fieldEncoding)
                        {
                            encoded ??= fields.ToArray() ?? [];
                            encoded[index] = fields[index] with { Encoding = fieldEncoding };
                        }
                    }
                    if (encoded is not null)
                    {
                        fields = new ArrayOf<DataSetField>(encoded);
                    }
                }
                JsonDataSetMessageContentMask mask = s_jsonDataSetDefaults.ContentMask;
                if (settings.TryGetValue(out JsonDataSetWriterMessageDataType? json) && json is not null)
                {
                    mask = (JsonDataSetMessageContentMask)json.DataSetMessageContentMask;
                }
                return new JsonDataSetMessageV2
                {
                    ContentMask = mask,
                    DataSetWriterId = writer.DataSetWriterId,
                    DataSetWriterName = writer.Name,
                    WriterGroupName = Name,
                    PublisherId = PubSubAddressing.PublisherId,
                    SequenceNumber = sequenceNumber,
                    Timestamp = timestamp,
                    MetaDataVersion = version,
                    MessageType = messageType,
                    Fields = fields,
                    FieldContentMask = writer.FieldContentMask
                };
            }

            settings.TryGetValue(out UadpDataSetWriterMessageDataType? uadp);
            return new UadpDataSetMessageV2
            {
                ContentMask = uadp is null
                    ? UadpDataSetMessageContentMask.None
                    : (UadpDataSetMessageContentMask)uadp.DataSetMessageContentMask,
                ConfiguredSize = uadp?.ConfiguredSize ?? 0,
                DataSetWriterId = writer.DataSetWriterId,
                SequenceNumber = sequenceNumber,
                Timestamp = timestamp,
                MetaDataVersion = version,
                MessageType = messageType,
                Fields = fields,
                FieldEncoding = fieldEncoding,
                FieldContentMask = writer.FieldContentMask
            };
        }

        /// <summary>
        /// Distributes the DataSetMessages of one publishing cycle over the
        /// NetworkMessages the UADP DataSetOrdering of the group asks for
        /// (Part 14 §6.3.1.1.3): <c>Undefined</c> keeps one NetworkMessage in
        /// writer order; <c>AscendingWriterId</c> orders by DataSetWriterId and
        /// groups the DataSetMessages by the NetworkMessageNumber configured on
        /// their writer (§6.3.1.3.4); the DataSetMessages of writers without a
        /// configured number (0) follow in one NetworkMessage that the
        /// connection fills up to the MaxNetworkMessageSize and splits into
        /// further NetworkMessages when they do not fit;
        /// <c>AscendingWriterIdSingle</c> sends one NetworkMessage per
        /// DataSetMessage in DataSetWriterId order. The returned number is the
        /// configured one or 0; <see cref="TakeNetworkMessageNumber"/> makes
        /// the numbers unique within the PublishingInterval.
        /// </summary>
        private List<(ushort NetworkMessageNumber, List<PubSubDataSetMessage> Messages)> ArrangeNetworkMessages(
            List<PubSubDataSetMessage> dataSetMessages)
        {
            DataSetOrderingType ordering = DataSetOrderingType.Undefined;
            if (!string.Equals(GetEncodingProfile(), Profiles.PubSubMqttJsonTransport, StringComparison.Ordinal) &&
                Configuration.MessageSettings.TryGetValue(out UadpWriterGroupMessageDataType? uadp) &&
                uadp is not null)
            {
                ordering = uadp.DataSetOrdering;
            }
            if (ordering is not DataSetOrderingType.AscendingWriterId and
                not DataSetOrderingType.AscendingWriterIdSingle)
            {
                return [(1, dataSetMessages)];
            }

            // An event writer can contribute many messages, which have to stay
            // in their order: OrderBy is stable, List.Sort is not.
            var result = new List<(ushort, List<PubSubDataSetMessage>)>();
            if (ordering == DataSetOrderingType.AscendingWriterIdSingle)
            {
                foreach (PubSubDataSetMessage message in dataSetMessages.OrderBy(static m => m.DataSetWriterId))
                {
                    result.Add((GetConfiguredNetworkMessageNumber(message.DataSetWriterId), [message]));
                }
                return result;
            }

            // Fixed numbers first in ascending order, the unassigned writers last.
            foreach ((ushort number, PubSubDataSetMessage message) in dataSetMessages
                .Select(m => (Number: GetConfiguredNetworkMessageNumber(m.DataSetWriterId), Message: m))
                .OrderBy(static m => m.Number == 0 ? ushort.MaxValue + 1 : m.Number)
                .ThenBy(static m => m.Message.DataSetWriterId))
            {
                if (result.Count == 0 || result[^1].Item1 != number)
                {
                    result.Add((number, []));
                }
                result[^1].Item2.Add(message);
            }
            return result;
        }

        private ushort GetConfiguredNetworkMessageNumber(ushort dataSetWriterId)
        {
            return m_writersById.TryGetValue(dataSetWriterId, out DataSetWriter? writer) &&
                writer.Configuration.MessageSettings.TryGetValue(out UadpDataSetWriterMessageDataType? settings) &&
                settings is not null
                    ? settings.NetworkMessageNumber
                    : (ushort)0;
        }

        private PubSubNetworkMessage BuildNetworkMessage(
            List<PubSubDataSetMessage> dataSetMessages,
            ushort networkMessageNumber)
        {
            string profile = GetEncodingProfile();
            ExtensionObject settings = Configuration.MessageSettings;
            ushort sequenceNumber = unchecked((ushort)Interlocked.Increment(ref m_networkSequenceNumber));
            if (string.Equals(profile, Profiles.PubSubMqttJsonTransport, StringComparison.Ordinal))
            {
                JsonNetworkMessageContentMask mask = s_jsonNetworkDefaults.ContentMask;
                if (settings.TryGetValue(out JsonWriterGroupMessageDataType? json) && json is not null)
                {
                    mask = (JsonNetworkMessageContentMask)json.NetworkMessageContentMask;
                }
                return new JsonNetworkMessageV2
                {
                    ContentMask = mask,
                    WriterGroupId = WriterGroupId,
                    WriterGroupName = Name,
                    DataSetMessages = dataSetMessages,
                    PublisherId = PubSubAddressing.PublisherId,
                    DataSetClassId = GetDataSetClassId(
                        (mask & JsonNetworkMessageContentMask.DataSetClassId) != 0,
                        dataSetMessages),
                    SingleMessageMode = IsJsonSingleMessageMode() && dataSetMessages.Count == 1
                };
            }
            settings.TryGetValue(out UadpWriterGroupMessageDataType? uadp);
            UadpNetworkMessageContentMask uadpMask = uadp is null
                ? UadpNetworkMessageContentMask.None
                : (UadpNetworkMessageContentMask)uadp.NetworkMessageContentMask;
            m_sendsNetworkMessageNumber =
                (uadpMask & UadpNetworkMessageContentMask.NetworkMessageNumber) != 0;
            return new UadpNetworkMessageV2
            {
                ContentMask = uadpMask,
                WriterGroupId = WriterGroupId,
                GroupVersion = uadp?.GroupVersion ?? 0,
                SequenceNumber = sequenceNumber,
                // The DataSetOrdering decides how many NetworkMessages the
                // group publishes per PublishingInterval and their numbers;
                // the chunk NetworkMessages a NetworkMessage may be split into
                // continue from its number (Part 14 §6.3.1.3.4).
                NetworkMessageNumber = TakeNetworkMessageNumber(networkMessageNumber),
                Timestamp = DateTimeUtc.From(m_timeProvider.GetUtcNow()),
                DataSetClassId = GetDataSetClassId(
                    (uadpMask & UadpNetworkMessageContentMask.DataSetClassId) != 0,
                    dataSetMessages),
                DataSetMessages = dataSetMessages,
                PublisherId = PubSubAddressing.PublisherId
            };
        }

        /// <summary>
        /// Returns the DataSetClassId of a NetworkMessage that carries
        /// <paramref name="dataSetMessages"/>: only the writers of these
        /// DataSetMessages have to share one DataSetClassId, so a group whose
        /// DataSetOrdering sends them in separate NetworkMessages may mix them.
        /// </summary>
        private Uuid GetDataSetClassId(bool enabled, List<PubSubDataSetMessage> dataSetMessages)
        {
            if (!enabled || m_writers.Count == 0)
            {
                return Uuid.Empty;
            }
            Uuid? classId = null;
            IEnumerable<ushort> writerIds = dataSetMessages.Count > 0
                ? dataSetMessages.Select(static m => m.DataSetWriterId)
                : m_writersById.Keys;
            foreach (ushort writerId in writerIds)
            {
                if (!m_writersById.TryGetValue(writerId, out DataSetWriter? writer))
                {
                    continue;
                }
                Uuid writerClassId = writer.PublishedDataSet.MetaData.DataSetClassId;
                if (classId is null)
                {
                    classId = writerClassId;
                }
                else if (classId.Value != writerClassId)
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        "A network message cannot carry different DataSetClassIds.");
                }
            }
            return classId ?? m_writers[0].PublishedDataSet.MetaData.DataSetClassId;
        }

        /// <summary>
        /// Returns <see langword="true"/> when the writer group's
        /// <see cref="JsonWriterGroupMessageDataType.NetworkMessageContentMask"/>
        /// has <see cref="JsonNetworkMessageContentMask.SingleDataSetMessage"/>
        /// set.
        /// </summary>
        /// <remarks>
        /// Implements the runtime enforcement of
        /// <see href="https://reference.opcfoundation.org/Core/Part14/v105/docs/7.3.4.7.3">
        /// Part 14 §7.3.4.7.3</see> and
        /// <see href="https://reference.opcfoundation.org/Core/Part14/v105/docs/A.3.3">
        /// Annex A.3.3</see>: when the writer group is configured with
        /// the <c>SingleDataSetMessage</c> bit, the publisher emits the
        /// flat single-message JSON envelope.
        /// </remarks>
        private bool IsJsonSingleMessageMode()
        {
            ExtensionObject settings = Configuration.MessageSettings;
            if (settings.IsNull)
            {
                return false;
            }
            if (!settings.TryGetValue(out JsonWriterGroupMessageDataType? json) || json is null)
            {
                return false;
            }
            return (json.NetworkMessageContentMask &
                (uint)JsonNetworkMessageContentMask.SingleDataSetMessage) != 0;
        }

        private string GetEncodingProfile()
        {
            return EncodingProfileOverride ?? Profiles.PubSubUdpUadpTransport;
        }

        /// <summary>
        /// Encoding profile URI used when materialising
        /// <see cref="PubSubNetworkMessage"/>s. Set by the owning
        /// <c>PubSubConnection</c> after construction.
        /// </summary>
        public string? EncodingProfileOverride { get; set; }

        /// <summary>
        /// PublisherId carried on each network message. Set by the owning
        /// <c>PubSubConnection</c> after construction.
        /// </summary>
        internal PublisherIdHolder PubSubAddressing { get; set; } = new();

        private PubSubDataSetMessage BuildKeepAliveMessage(DataSetWriter writer)
        {
            // Per Part 14 §6.2.9.6, §7.2.4.5.5 (UADP) and §7.2.5.2 (JSON):
            // a KeepAlive DataSetMessage carries the writer's identity,
            // a fresh SequenceNumber, the current Timestamp and the last
            // known MetaDataVersion. The field list is empty so that the
            // subscriber resets its MessageReceiveTimeout without any
            // dataset data being conveyed.
            WriterRuntimeState runtime = m_writerState[writer.DataSetWriterId];
            uint sequenceNumber = ++runtime.SequenceNumber;
            var now = DateTimeUtc.From(m_timeProvider.GetUtcNow());
            ConfigurationVersionDataType metaDataVersion = runtime.LastSnapshot is not null
                ? runtime.LastSnapshot.MetaDataVersion
                : new ConfigurationVersionDataType();

            return BuildDataSetMessage(
                writer, sequenceNumber, now, metaDataVersion, PubSubDataSetMessageType.KeepAlive, []);
        }

        private bool ShouldEmitKeepAlive()
        {
            if (Schedule.KeepAliveTime <= TimeSpan.Zero)
            {
                return false;
            }
            long elapsedTicks = m_timeProvider.GetTimestamp() - Interlocked.Read(ref m_lastPublishedTicks);
            TimeSpan elapsed = m_timeProvider.GetElapsedTime(0, elapsedTicks);
            return elapsed >= Schedule.KeepAliveTime;
        }

        private static bool FieldChanged(
            DataSetField a, DataSetField b, DeadbandDescriptor deadband)
        {
            if (ReferenceEquals(a, b))
            {
                return false;
            }
            if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal))
            {
                return true;
            }
            return DeadbandFilter.PassesFilter(a, b, deadband);
        }

        private static DeadbandDescriptor[]? GetDeadbandDescriptors(
            IPublishedDataSet publishedDataSet)
        {
            if (publishedDataSet is not PublishedDataSet concrete)
            {
                return null;
            }
            ExtensionObject src = concrete.Configuration.DataSetSource;
            if (src.IsNull ||
                !src.TryGetValue(out PublishedDataItemsDataType? items) ||
                items is null ||
                items.PublishedData.IsNull)
            {
                return null;
            }
            var result = new DeadbandDescriptor[items.PublishedData.Count];
            for (int i = 0; i < items.PublishedData.Count; i++)
            {
                PublishedVariableDataType pv = items.PublishedData[i];
                if (pv is null)
                {
                    result[i] = default;
                    continue;
                }
                result[i] = new DeadbandDescriptor(
                    (DeadbandType)pv.DeadbandType,
                    pv.DeadbandValue,
                    null);
            }
            return result;
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            await DisableAsync(CancellationToken.None).ConfigureAwait(false);
            m_publishLock.Dispose();
        }

        private sealed class WriterRuntimeState
        {
            public uint SequenceNumber;
            public uint CyclesSinceKeyFrame;
            public PublishedDataSetSnapshot? LastSnapshot;
        }

        private int m_networkSequenceNumber;
        private int m_networkMessageNumber;
        private volatile bool m_sendsNetworkMessageNumber;
        private static readonly JsonDataSetMessageV2 s_jsonDataSetDefaults = new();
        private static readonly JsonNetworkMessageV2 s_jsonNetworkDefaults = new();

        internal sealed class PublisherIdHolder
        {
            public PublisherId PublisherId { get; set; }
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="WriterGroup"/>.
    /// </summary>
    internal static partial class WriterGroupLog
    {
        [LoggerMessage(EventId = PubSubEventIds.WriterGroup + 0, Level = LogLevel.Error,
            Message = "WriterGroup {Group} publish failed.")]
        public static partial void WriterGroupPublishFailed(this ILogger logger, Exception exception, string group);

        [LoggerMessage(EventId = PubSubEventIds.WriterGroup + 1, Level = LogLevel.Error,
            Message = "Sampling failed for writer {Writer}.")]
        public static partial void SamplingFailed(this ILogger logger, Exception exception, string? writer);
    }
}
