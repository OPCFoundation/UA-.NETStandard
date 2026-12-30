// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
#if NETFRAMEWORK
using System.Runtime.InteropServices;
#endif
using System.Threading;
using System.Threading.Tasks;
using Dekaf;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Security;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.PubSub.Kafka.Internal
{
    /// <summary>
    /// Dekaf-backed implementation of <see cref="IKafkaClientAdapter"/>.
    /// </summary>
    /// <remarks>
    /// The adapter owns a lazily created <see cref="IKafkaProducer{TKey,TValue}"/>
    /// (built on first produce) and a lazily created
    /// <see cref="IKafkaConsumer{TKey,TValue}"/> plus a background consume
    /// loop (built on first subscribe), so a send-only or receive-only
    /// connection never instantiates the unused half. Dekaf is a pure-managed
    /// Kafka client and is therefore usable by NativeAOT publishers.
    /// </remarks>
    internal sealed class DekafKafkaClientAdapter : IKafkaClientAdapter
    {
        private const string ContentTypeHeader = "content-type";

        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;
        private readonly Lock m_sync = new();
        private readonly SemaphoreSlim m_clientGate = new(1, 1);
        private readonly List<string> m_subscribedTopics = [];

        private KafkaConnectionOptions? m_options;
        private string? m_groupId;
        private IKafkaProducer<byte[], byte[]>? m_producer;
        private IKafkaConsumer<byte[], byte[]>? m_consumer;
        private CancellationTokenSource? m_loopCts;
        private Task? m_consumeTask;
        private bool m_connected;
        private bool m_disposed;

        /// <summary>
        /// Initializes a new <see cref="DekafKafkaClientAdapter"/>.
        /// </summary>
        /// <param name="telemetry">Telemetry context.</param>
        /// <param name="timeProvider">Clock for receive-time stamps.</param>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="telemetry"/> is <see langword="null"/>;
        /// <paramref name="timeProvider"/> is <see langword="null"/>.
        /// </exception>
        public DekafKafkaClientAdapter(ITelemetryContext telemetry, TimeProvider timeProvider)
        {
            if (telemetry is null)
            {
                throw new ArgumentNullException(nameof(telemetry));
            }
            if (timeProvider is null)
            {
                throw new ArgumentNullException(nameof(timeProvider));
            }
            m_logger = telemetry.CreateLogger<DekafKafkaClientAdapter>();
            m_timeProvider = timeProvider;
        }

        /// <inheritdoc/>
        public bool IsConnected
        {
            get
            {
                lock (m_sync)
                {
                    return m_connected;
                }
            }
        }

        /// <inheritdoc/>
        public event EventHandler<KafkaIncomingMessageEventArgs>? IncomingMessage;

        /// <inheritdoc/>
        public event EventHandler<KafkaConnectionStateChangedEventArgs>? ConnectionStateChanged;

        /// <inheritdoc/>
        public ValueTask ConnectAsync(KafkaConnectionOptions options, CancellationToken ct)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            ValidateCredentialTransport(options);
            ValidateDekafSupport(options);

            bool raiseConnected;
            lock (m_sync)
            {
                m_options = options;
                // Resolve the consumer group once per connection, so a consumer
                // rebuilt after a failure rejoins the same group and keeps its
                // committed offsets.
                if (!string.IsNullOrEmpty(options.GroupId) || m_groupId is null)
                {
                    m_groupId = ResolveGroupId(options);
                }
                m_loopCts ??= new CancellationTokenSource();
                raiseConnected = !m_connected;
                m_connected = true;
            }
            m_logger.KafkaAdapterConnected(
                string.IsNullOrEmpty(options.BootstrapServers) ? options.Endpoint : options.BootstrapServers,
                options.SecurityProtocol);
            if (raiseConnected)
            {
                ConnectionStateChanged?.Invoke(
                    this,
                    new KafkaConnectionStateChangedEventArgs(isConnected: true, reason: null));
            }
            return default;
        }

        /// <inheritdoc/>
        public async ValueTask DisconnectAsync(CancellationToken ct)
        {
            await ShutdownAsync(raiseEvent: true).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask SubscribeAsync(IReadOnlyList<string> topics, CancellationToken ct)
        {
            if (topics is null)
            {
                throw new ArgumentNullException(nameof(topics));
            }
            ThrowIfDisposed();
            if (topics.Count == 0)
            {
                return;
            }

            await m_clientGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                IKafkaConsumer<byte[], byte[]> consumer = await EnsureConsumerAsync(ct).ConfigureAwait(false);
                bool changed = false;
                foreach (string topic in topics)
                {
                    if (!m_subscribedTopics.Contains(topic))
                    {
                        m_subscribedTopics.Add(topic);
                        changed = true;
                    }
                }
                if (changed)
                {
                    consumer.Subscribe([.. m_subscribedTopics]);
                }
                if (m_consumeTask is null)
                {
                    CancellationToken loopToken = m_loopCts!.Token;
                    bool enableAutoCommit = m_options!.EnableAutoCommit;
                    m_consumeTask = Task.Factory.StartNew(
                        () => ConsumeLoopAsync(consumer, enableAutoCommit, loopToken),
                        loopToken,
                        TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                        TaskScheduler.Default).Unwrap();
                }
            }
            finally
            {
                m_clientGate.Release();
            }
            m_logger.KafkaSubscribed(topics.Count);
        }

        /// <inheritdoc/>
        public async ValueTask UnsubscribeAsync(IReadOnlyList<string> topics, CancellationToken ct)
        {
            if (topics is null)
            {
                throw new ArgumentNullException(nameof(topics));
            }
            ThrowIfDisposed();
            if (topics.Count == 0)
            {
                return;
            }

            await m_clientGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (m_consumer is null)
                {
                    return;
                }
                bool changed = false;
                foreach (string topic in topics)
                {
                    if (m_subscribedTopics.Remove(topic))
                    {
                        changed = true;
                    }
                }
                if (changed)
                {
                    if (m_subscribedTopics.Count == 0)
                    {
                        m_consumer.Unsubscribe();
                    }
                    else
                    {
                        m_consumer.Subscribe([.. m_subscribedTopics]);
                    }
                }
            }
            finally
            {
                m_clientGate.Release();
            }
        }

        /// <inheritdoc/>
        public async ValueTask ProduceAsync(KafkaMessage message, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(message.Topic))
            {
                throw new ArgumentException("Kafka produce requires a topic.", nameof(message));
            }
            ThrowIfDisposed();

            Headers headers = CreateHeaders(message);
            byte[] key = message.Key.IsEmpty ? null! : message.Key.ToArray();
            byte[] value = message.Value.IsEmpty ? [] : message.Value.ToArray();
            ProducerMessage<byte[], byte[]> record = CreateProducerMessage(
                message.Topic,
                key,
                value,
                headers);

            await m_clientGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                IKafkaProducer<byte[], byte[]> producer = await EnsureProducerAsync(ct).ConfigureAwait(false);
                await producer.ProduceAsync(record, ct).ConfigureAwait(false);
            }
            finally
            {
                m_clientGate.Release();
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            lock (m_sync)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
            }
            await ShutdownAsync(raiseEvent: false).ConfigureAwait(false);
            m_clientGate.Dispose();
        }

        private async ValueTask ShutdownAsync(bool raiseEvent)
        {
            // Stop the consume loop before waiting for the client gate: a
            // consumer rebuild holds the gate while it waits for the broker, and
            // only this cancellation interrupts it.
            CancellationTokenSource? runningLoop;
            lock (m_sync)
            {
                runningLoop = m_loopCts;
            }
            try
            {
                runningLoop?.Cancel();
            }
            catch (Exception ex)
            {
                m_logger.KafkaConsumeLoopCancellationRaisedException(ex);
            }

            await m_clientGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                CancellationTokenSource? loopCts;
                Task? consumeTask;
                IKafkaConsumer<byte[], byte[]>? consumer;
                IKafkaProducer<byte[], byte[]>? producer;
                bool wasConnected;
                lock (m_sync)
                {
                    loopCts = m_loopCts;
                    m_loopCts = null;
                    consumeTask = m_consumeTask;
                    m_consumeTask = null;
                    consumer = m_consumer;
                    m_consumer = null;
                    producer = m_producer;
                    m_producer = null;
                    wasConnected = m_connected;
                    m_connected = false;
                    m_groupId = null;
                    m_subscribedTopics.Clear();
                }

                if (loopCts is not null)
                {
                    try
                    {
                        loopCts.Cancel();
                    }
                    catch (Exception ex)
                    {
                        m_logger.KafkaConsumeLoopCancellationRaisedException(ex);
                    }
                }
                if (consumeTask is not null)
                {
                    try
                    {
                        await consumeTask.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        m_logger.KafkaConsumeLoopTerminatedWithException(ex);
                    }
                }
                if (consumer is not null)
                {
                    try
                    {
                        await consumer.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        m_logger.KafkaConsumerCloseRaisedException(ex);
                    }
                    await consumer.DisposeAsync().ConfigureAwait(false);
                }
                if (producer is not null)
                {
                    try
                    {
                        using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await producer.FlushAsync(flushCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        m_logger.KafkaProducerFlushRaisedException(ex);
                    }
                    await producer.DisposeAsync().ConfigureAwait(false);
                }
                loopCts?.Dispose();

                if (raiseEvent && wasConnected)
                {
                    ConnectionStateChanged?.Invoke(
                        this,
                        new KafkaConnectionStateChangedEventArgs(
                            isConnected: false,
                            reason: "Kafka adapter disconnected."));
                }
            }
            finally
            {
                m_clientGate.Release();
            }
        }

        private async ValueTask<IKafkaProducer<byte[], byte[]>> EnsureProducerAsync(CancellationToken ct)
        {
            if (m_producer is not null)
            {
                return m_producer;
            }
            ProducerBuilder<byte[], byte[]> builder = Dekaf.Kafka.CreateProducer<byte[], byte[]>();
            ApplyProducerConfig(builder, m_options!);
            m_producer = await builder.BuildAsync(ct).ConfigureAwait(false);
            return m_producer;
        }

        private async ValueTask<IKafkaConsumer<byte[], byte[]>> EnsureConsumerAsync(CancellationToken ct)
        {
            if (m_consumer is not null)
            {
                return m_consumer;
            }
            m_consumer = await BuildConsumerAsync(m_options!, ct).ConfigureAwait(false);
            return m_consumer;
        }

        /// <summary>
        /// Test hook that replaces the Dekaf consumer builder. Receives the
        /// options and the group id resolved for the current connection.
        /// </summary>
        internal Func<KafkaConnectionOptions, string, CancellationToken, ValueTask<IKafkaConsumer<byte[], byte[]>>>?
            ConsumerFactory
        { get; set; }

        /// <summary>
        /// Test hook for the back-off before a failed consumer is rebuilt.
        /// </summary>
        internal Func<int, TimeSpan> ConsumeRetryDelay { get; set; } = GetConsumeRetryDelay;

        private async ValueTask<IKafkaConsumer<byte[], byte[]>> BuildConsumerAsync(
            KafkaConnectionOptions options,
            CancellationToken ct)
        {
            string groupId = m_groupId ?? ResolveGroupId(options);
            Func<KafkaConnectionOptions, string, CancellationToken, ValueTask<IKafkaConsumer<byte[], byte[]>>>? factory =
                ConsumerFactory;
            if (factory is not null)
            {
                return await factory(options, groupId, ct).ConfigureAwait(false);
            }
            ConsumerBuilder<byte[], byte[]> builder = Dekaf.Kafka.CreateConsumer<byte[], byte[]>();
            ApplyConsumerConfig(builder, options, groupId);
            return await builder.BuildAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Consumes records until the adapter is shut down. A failure of the
        /// consumer itself (for example a fetched batch the client cannot
        /// decompress, or a lost broker connection) does not end consumption:
        /// the consumer is rebuilt and re-subscribed after an exponential
        /// back-off, so one record from any producer on a subscribed topic
        /// cannot stop the subscriber for good.
        /// </summary>
        private async Task ConsumeLoopAsync(
            IKafkaConsumer<byte[], byte[]> consumer,
            bool enableAutoCommit,
            CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await foreach (ConsumeResult<byte[], byte[]> result in consumer.ConsumeAsync(ct)
                        .ConfigureAwait(false))
                    {
                        failures = 0;
                        if (result.IsPartitionEof)
                        {
                            continue;
                        }
                        try
                        {
                            DispatchRecord(result);
                            if (!enableAutoCommit)
                            {
                                await consumer.CommitAsync(ct).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            m_logger.FailedToDispatchInboundKafkaRecord(ex);
                        }
                    }
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    // The enumeration ended without cancellation: treat it like
                    // a failure so the consumer is rebuilt rather than spun.
                    throw new InvalidOperationException("Kafka consumer stopped delivering records.");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    failures++;
                    TimeSpan delay = ConsumeRetryDelay(failures);
                    m_logger.KafkaConsumeLoopRestarting(ex, failures, delay);
                    try
                    {
                        await m_timeProvider.Delay(delay, ct).ConfigureAwait(false);
                        IKafkaConsumer<byte[], byte[]>? rebuilt = await RebuildConsumerAsync(consumer, ct)
                            .ConfigureAwait(false);
                        if (rebuilt is null)
                        {
                            return;
                        }
                        consumer = rebuilt;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (Exception rebuildEx)
                    {
                        // Keep the old consumer and try again after the next back-off.
                        m_logger.KafkaConsumeLoopTerminatedUnexpectedly(rebuildEx);
                    }
                }
            }
        }

        private static TimeSpan GetConsumeRetryDelay(int failures)
        {
            double seconds = Math.Pow(2, Math.Min(Math.Max(failures - 1, 0), 5));
            return TimeSpan.FromSeconds(Math.Min(seconds, 30));
        }

        /// <summary>
        /// Replaces a failed consumer with a new one subscribed to the same
        /// topics. Returns <see langword="null"/> when the adapter was shut down
        /// or the failed consumer is no longer the current one.
        /// </summary>
        private async ValueTask<IKafkaConsumer<byte[], byte[]>?> RebuildConsumerAsync(
            IKafkaConsumer<byte[], byte[]> failed,
            CancellationToken ct)
        {
            await m_clientGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (m_disposed || !ReferenceEquals(m_consumer, failed) || m_options is null)
                {
                    return null;
                }
                IKafkaConsumer<byte[], byte[]> replacement = await BuildConsumerAsync(m_options, ct)
                    .ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    // Shut down while the replacement was being built.
                    await replacement.DisposeAsync().ConfigureAwait(false);
                    return null;
                }
                if (m_subscribedTopics.Count > 0)
                {
                    replacement.Subscribe([.. m_subscribedTopics]);
                }
                m_consumer = replacement;
                // The replacement is already current: a failure to clean up the
                // failed consumer must not stop the loop from switching to it.
                try
                {
                    await failed.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.KafkaConsumerCloseRaisedException(ex);
                }
                try
                {
                    await failed.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.KafkaConsumerCloseRaisedException(ex);
                }
                return replacement;
            }
            finally
            {
                m_clientGate.Release();
            }
        }

        private void DispatchRecord(ConsumeResult<byte[], byte[]> result)
        {
            string? contentType = null;
            Dictionary<string, string>? extraHeaders = null;
            IReadOnlyList<Header>? headers = result.Headers;
            if (headers is not null && headers.Count > 0)
            {
                foreach (Header header in headers)
                {
                    string headerValue;
                    if (header.IsValueNull)
                    {
                        headerValue = string.Empty;
                    }
#if NETFRAMEWORK
                    else if (MemoryMarshal.TryGetArray(
                        header.Value,
                        out ArraySegment<byte> segment) &&
                        segment.Array is not null)
                    {
                        headerValue = System.Text.Encoding.UTF8.GetString(
                            segment.Array,
                            segment.Offset,
                            segment.Count);
                    }
                    else
                    {
                        headerValue = System.Text.Encoding.UTF8.GetString(header.Value.ToArray());
                    }
#else
                    else
                    {
                        headerValue = System.Text.Encoding.UTF8.GetString(header.Value.Span);
                    }
#endif
                    if (string.Equals(header.Key, ContentTypeHeader, StringComparison.OrdinalIgnoreCase))
                    {
                        contentType = headerValue;
                        continue;
                    }
                    extraHeaders ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    extraHeaders[header.Key] = headerValue;
                }
            }
            byte[]? keyOrNull = result.Key;
            byte[]? valueOrNull = result.Value;
            byte[] key = keyOrNull ?? [];
            byte[] value = valueOrNull ?? [];
            var message = new KafkaMessage(result.Topic, key, value, contentType, extraHeaders);
            var args = new KafkaIncomingMessageEventArgs(
                message,
                DateTimeUtc.From(m_timeProvider.GetUtcNow()));
            IncomingMessage?.Invoke(this, args);
        }

        private void ThrowIfDisposed()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException(nameof(DekafKafkaClientAdapter));
            }
        }

        private static Headers CreateHeaders(KafkaMessage message)
        {
            var headers = Headers.Create();
            if (!string.IsNullOrEmpty(message.ContentType))
            {
                headers.Add(ContentTypeHeader, message.ContentType);
            }
            if (message.Headers is not null)
            {
                foreach (KeyValuePair<string, string> header in message.Headers)
                {
                    headers.Add(header.Key, header.Value);
                }
            }
            return headers;
        }

        private static void ApplyProducerConfig(
            ProducerBuilder<byte[], byte[]> builder,
            KafkaConnectionOptions options)
        {
            ApplyProducerCommonConfig(builder, options);
            KafkaDeliveryGuarantee guarantee = options.DeliveryGuarantee.ToDeliveryGuarantee();
            builder.WithAcks(MapAcks(guarantee.Acks))
                .WithIdempotence(guarantee.EnableIdempotence)
                .WithDeliveryTimeout(options.MessageTimeout);
        }

        private static void ApplyConsumerConfig(
            ConsumerBuilder<byte[], byte[]> builder,
            KafkaConnectionOptions options,
            string groupId)
        {
            ApplyConsumerCommonConfig(builder, options);
            builder.WithGroupId(groupId)
                .WithAutoOffsetReset(MapAutoOffsetReset(options.AutoOffsetReset))
                .WithOffsetCommitMode(options.EnableAutoCommit ? OffsetCommitMode.Auto : OffsetCommitMode.Manual);
        }

        private static void ApplyProducerCommonConfig(
            ProducerBuilder<byte[], byte[]> builder,
            KafkaConnectionOptions options)
        {
            builder.WithBootstrapServers(ResolveBootstrapServers(options));
            if (!string.IsNullOrEmpty(options.ClientId))
            {
                builder.WithClientId(options.ClientId);
            }
            ApplyProducerSecurity(builder, options);
        }

        private static void ApplyConsumerCommonConfig(
            ConsumerBuilder<byte[], byte[]> builder,
            KafkaConnectionOptions options)
        {
            builder.WithBootstrapServers(ResolveBootstrapServers(options));
            if (!string.IsNullOrEmpty(options.ClientId))
            {
                builder.WithClientId(options.ClientId);
            }
            ApplyConsumerSecurity(builder, options);
        }

        private static void ApplyProducerSecurity(
            ProducerBuilder<byte[], byte[]> builder,
            KafkaConnectionOptions options)
        {
            if (UseTls(options))
            {
                builder.UseTls(CreateTlsConfig(options));
            }
            switch (options.SaslMechanism)
            {
                case KafkaSaslMechanism.None:
                    break;
                case KafkaSaslMechanism.Plain:
                    builder.WithSaslPlain(RequireUserName(options), ResolvePassword(options));
                    break;
                case KafkaSaslMechanism.ScramSha256:
                    builder.WithSaslScramSha256(RequireUserName(options), ResolvePassword(options));
                    break;
                case KafkaSaslMechanism.ScramSha512:
                    builder.WithSaslScramSha512(RequireUserName(options), ResolvePassword(options));
                    break;
                default:
                    throw CreateUnsupportedSaslMechanismException(options.SaslMechanism);
            }
        }

        private static void ApplyConsumerSecurity(
            ConsumerBuilder<byte[], byte[]> builder,
            KafkaConnectionOptions options)
        {
            if (UseTls(options))
            {
                builder.UseTls(CreateTlsConfig(options));
            }
            switch (options.SaslMechanism)
            {
                case KafkaSaslMechanism.None:
                    break;
                case KafkaSaslMechanism.Plain:
                    builder.WithSaslPlain(RequireUserName(options), ResolvePassword(options));
                    break;
                case KafkaSaslMechanism.ScramSha256:
                    builder.WithSaslScramSha256(RequireUserName(options), ResolvePassword(options));
                    break;
                case KafkaSaslMechanism.ScramSha512:
                    builder.WithSaslScramSha512(RequireUserName(options), ResolvePassword(options));
                    break;
                default:
                    throw CreateUnsupportedSaslMechanismException(options.SaslMechanism);
            }
        }

        private static TlsConfig CreateTlsConfig(KafkaConnectionOptions options)
        {
            KafkaTlsOptions? tls = options.Tls;
            if (tls is null)
            {
                return new TlsConfig();
            }
            if (string.IsNullOrEmpty(tls.ClientCertificatePath) != string.IsNullOrEmpty(tls.ClientKeyPath))
            {
                throw new NotSupportedException(
                    "Dekaf mutual TLS requires both KafkaTlsOptions.ClientCertificatePath and " +
                    "KafkaTlsOptions.ClientKeyPath.");
            }
            var config = new TlsConfig();
            SetTlsConfigValue(config, "CaCertificatePath", tls.CaCertificatePath);
            SetTlsConfigValue(config, "ClientCertificatePath", tls.ClientCertificatePath);
            SetTlsConfigValue(config, "ClientKeyPath", tls.ClientKeyPath);
            SetTlsConfigValue(config, "ValidateServerCertificate", tls.ValidateServerCertificate);
            return config;
        }

        private static void SetTlsConfigValue<T>(TlsConfig config, string propertyName, T value)
        {
            System.Reflection.PropertyInfo? property = typeof(TlsConfig).GetProperty(propertyName);
            if (property?.SetMethod is null)
            {
                throw new NotSupportedException(
                    $"The loaded Dekaf TLS configuration type does not expose a writable {propertyName} property.");
            }
            property.SetValue(config, value);
        }

        private static ProducerMessage<byte[], byte[]> CreateProducerMessage(
            string topic,
            byte[] key,
            byte[] value,
            Headers headers)
        {
#if NETFRAMEWORK
            return new ProducerMessage<byte[], byte[]>
            {
                Topic = topic,
                Key = key,
                Value = value,
                Headers = headers
            };
#else
            var message = (ProducerMessage<byte[], byte[]>)
                System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                    typeof(ProducerMessage<byte[], byte[]>));
            SetProducerMessageValue(message, "Topic", topic);
            SetProducerMessageValue(message, "Key", key);
            SetProducerMessageValue(message, "Value", value);
            SetProducerMessageValue(message, "Headers", headers);
            return message;
#endif
        }

#if !NETFRAMEWORK
        private static void SetProducerMessageValue<T>(
            ProducerMessage<byte[], byte[]> message,
            string propertyName,
            T value)
        {
            System.Reflection.PropertyInfo? property = typeof(ProducerMessage<byte[], byte[]>)
                .GetProperty(propertyName);
            if (property?.SetMethod is null)
            {
                throw new NotSupportedException(
                    $"The loaded Dekaf producer message type does not expose a writable {propertyName} property.");
            }
            property.SetValue(message, value);
        }
#endif

        private static void ValidateDekafSupport(KafkaConnectionOptions options)
        {
            if (options.SaslMechanism == KafkaSaslMechanism.OAuthBearer)
            {
                throw CreateUnsupportedSaslMechanismException(options.SaslMechanism);
            }
            _ = CreateTlsConfig(options);
        }

        private static void ValidateCredentialTransport(KafkaConnectionOptions options)
        {
            if (options.SaslMechanism == KafkaSaslMechanism.None ||
                string.IsNullOrEmpty(options.UserName))
            {
                return;
            }
            bool useTls = options.SecurityProtocol
                    is KafkaSecurityProtocol.Ssl
                    or KafkaSecurityProtocol.SaslSsl ||
                (options.Tls?.UseTls ?? false);
            if (!useTls && !options.AllowCredentialsOverPlaintext)
            {
                throw new InvalidOperationException(
                    "Kafka SASL credentials require TLS unless " +
                    "KafkaConnectionOptions.AllowCredentialsOverPlaintext is set.");
            }
        }

        private static string ResolveBootstrapServers(KafkaConnectionOptions options)
        {
            string bootstrap = options.BootstrapServers;
            if (string.IsNullOrEmpty(bootstrap) && !string.IsNullOrEmpty(options.Endpoint))
            {
                bootstrap = KafkaEndpointParser.Parse(options.Endpoint).BootstrapServers;
            }
            return bootstrap;
        }

        private static bool UseTls(KafkaConnectionOptions options)
        {
            return options.SecurityProtocol
                    is KafkaSecurityProtocol.Ssl
                    or KafkaSecurityProtocol.SaslSsl ||
                (options.Tls?.UseTls ?? false);
        }

        private static string RequireUserName(KafkaConnectionOptions options)
        {
            if (string.IsNullOrEmpty(options.UserName))
            {
                throw new InvalidOperationException(
                    "Kafka SASL authentication requires KafkaConnectionOptions.UserName.");
            }
            return options.UserName;
        }

        private static string ResolvePassword(KafkaConnectionOptions options)
        {
            if (options.PasswordBytes is not { Length: > 0 } passwordBytes)
            {
                throw new InvalidOperationException(
                    "Kafka SASL authentication requires KafkaConnectionOptions.PasswordBytes.");
            }
            return System.Text.Encoding.UTF8.GetString(passwordBytes);
        }

        private static string ResolveGroupId(KafkaConnectionOptions options)
        {
            if (!string.IsNullOrEmpty(options.GroupId))
            {
                return options.GroupId;
            }
            string prefix = string.IsNullOrEmpty(options.ClientId) ? "opcua-pubsub" : options.ClientId;
            return string.Concat(
                prefix,
                "-",
                Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        }

        private static Acks MapAcks(KafkaAcks acks)
        {
            return acks switch
            {
                KafkaAcks.None => Acks.None,
                KafkaAcks.Leader => Acks.Leader,
                KafkaAcks.All => Acks.All,
                _ => Acks.All
            };
        }

        private static AutoOffsetReset MapAutoOffsetReset(KafkaAutoOffsetReset autoOffsetReset)
        {
            return autoOffsetReset switch
            {
                KafkaAutoOffsetReset.Earliest => AutoOffsetReset.Earliest,
                KafkaAutoOffsetReset.Latest => AutoOffsetReset.Latest,
                _ => AutoOffsetReset.Latest
            };
        }

        private static NotSupportedException CreateUnsupportedSaslMechanismException(KafkaSaslMechanism mechanism)
        {
            return new NotSupportedException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Dekaf Kafka adapter does not support SASL mechanism '{0}'.",
                    mechanism));
        }
    }
}
