// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies value sources and the attribute middleware of asynchronous node managers.
    /// </summary>
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// Complete and bound a provider's optional samples before requesting more, while
        /// preserving the order and full input of each middleware callback.
        /// </summary>
        [TestCase(128, false)]
        [TestCase(16384, true)]
        public async Task ExternalReadResponseBudgetCompletesProvidersInOrderAsync(int budget, bool coalesced)
        {
            ITestNodeManager manager = CreateManager();
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            await using (dispatcher.ConfigureAwait(false))
            {
                var encoding = new ServiceMessageContext(m_mockServer.Object.Telemetry, m_mockServer.Object.Factory)
                {
                    MaxByteStringLength = 4096
                };
                m_mockServer.SetupGet(server => server.MessageContext).Returns(encoding);
                var log = new List<int>();
                var first = new BudgetProvider(log);
                var second = new BudgetProvider(log);
                var requests = new ReadValueId[4];
                for (int i = 0; i < requests.Length; i++)
                {
                    BaseDataVariableState node = await AddVariableAsync(
                        manager, "External" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), 0)
                        .ConfigureAwait(false);
                    node.ValueSource = new ExternalValueSource(i == 2 ? second : first, i + 1);
                    node.DataType = DataTypeIds.ByteString;
                    node.OmitValueOnResponseOverflow = true;
                    requests[i] = new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value };
                }
                ((AsyncCustomNodeManager)manager).UseMiddleware(AttributeMiddleware.TransformRead(
                    Attributes.Value, (in AttributeAccess _, ref DataValue value) =>
                    {
                        Assert.That(value.WrappedValue.TryGetValue(out ByteString bytes), Is.True);
                        log.Add(bytes.Span[0]);
                    }));
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(budget);
                (ArrayOf<DataValue> values, _) = await dispatcher.ReadAsync(
                    context, 0, TimestampsToReturn.Neither, requests).ConfigureAwait(false);

                Assert.That(log, Is.EqualTo(coalesced ? s_externalCoalescedOrder : s_externalBudgetOrder));
                Assert.That(values.Count, Is.EqualTo(4));
                for (int i = 0; i < 3; i++)
                {
                    Assert.That(values[i].StatusCode,
                        Is.EqualTo(coalesced ? StatusCodes.Good : StatusCodes.BadEncodingLimitsExceeded));
                    Assert.That(values[i].WrappedValue.IsNull, Is.EqualTo(!coalesced));
                }
                Assert.That(values[3].WrappedValue.TryGetValue(out ByteString last), Is.True);
                Assert.That(last.Span[0], Is.EqualTo(4));
            }
        }

        /// <summary>
        /// A JSON read never omits a value, but bounds the samples it requests ahead of an
        /// earlier provider: the fourth value is not read with the first two.
        /// </summary>
        [Test]
        public async Task JsonExternalReadBoundsTheReadAheadAsync()
        {
            ITestNodeManager manager = CreateManager();
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            await using (dispatcher.ConfigureAwait(false))
            {
                var encoding = new ServiceMessageContext(m_mockServer.Object.Telemetry, m_mockServer.Object.Factory)
                {
                    MaxByteStringLength = 4096
                };
                m_mockServer.SetupGet(server => server.MessageContext).Returns(encoding);
                var log = new List<int>();
                var first = new BudgetProvider(log);
                var second = new BudgetProvider(log);
                var requests = new ReadValueId[4];
                for (int i = 0; i < requests.Length; i++)
                {
                    BaseDataVariableState node = await AddVariableAsync(
                        manager, "JsonExternal" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), 0)
                        .ConfigureAwait(false);
                    node.ValueSource = new ExternalValueSource(i == 2 ? second : first, i + 1);
                    node.DataType = DataTypeIds.ByteString;
                    node.OmitValueOnResponseOverflow = true;
                    requests[i] = new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value };
                }
                using OperationContext context = CreateContext(RequestEncoding.Json);
                context.Execution.StartResponseBudget(4000);
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.ReadAsync(context, 0, TimestampsToReturn.Neither, requests)
                        .ConfigureAwait(false));

                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                Assert.That(log, Is.EqualTo(s_externalJsonReads));
            }
        }

        /// <summary>
        /// Alternating inexpensive optional scalars require one device round trip per
        /// provider, without running the completion middleware out of request order.
        /// </summary>
        [Test]
        public async Task ExternalReadResponseBudgetCoalescesAlternatingScalarsAsync()
        {
            ITestNodeManager manager = CreateManager();
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            await using (dispatcher.ConfigureAwait(false))
            {
                var first = new BatchRecordingProvider();
                var second = new BatchRecordingProvider();
                var requests = new ReadValueId[100];
                for (int i = 0; i < requests.Length; i++)
                {
                    BaseDataVariableState node = await AddVariableAsync(
                        manager, "Scalar" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), 0)
                        .ConfigureAwait(false);
                    node.ValueSource = new ExternalValueSource(i % 2 == 0 ? first : second, i + 1);
                    node.OmitValueOnResponseOverflow = true;
                    requests[i] = new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value };
                }
                var completed = new List<int>();
                ((AsyncCustomNodeManager)manager).UseMiddleware(AttributeMiddleware.TransformRead(
                    Attributes.Value, (in AttributeAccess _, ref DataValue value) =>
                        completed.Add(value.WrappedValue.GetInt32())));
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(4096);
                (ArrayOf<DataValue> values, _) = await dispatcher.ReadAsync(
                    context, 0, TimestampsToReturn.Neither, requests).ConfigureAwait(false);

                Assert.That(first.Batches, Has.Count.EqualTo(1));
                Assert.That(second.Batches, Has.Count.EqualTo(1));
                Assert.That(first.Batches[0], Has.Length.EqualTo(50));
                Assert.That(second.Batches[0], Has.Length.EqualTo(50));
                Assert.That(completed, Has.Count.EqualTo(requests.Length));
                for (int i = 0; i < requests.Length; i++)
                {
                    Assert.That(completed[i], Is.EqualTo(i + 1));
                    Assert.That(values[i].WrappedValue.GetInt32(), Is.EqualTo(i + 1));
                }
            }
        }

        private sealed class BudgetProvider(List<int> log) : IValueIo
        {
            public ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads)
            {
                log.Add(-reads.Length);
                foreach (ref ValueIoRead read in reads.Span)
                {
                    int id = (int)read.Address!;
                    var bytes = new byte[id == 4 ? 4 : 4096];
                    bytes[0] = (byte)id;
                    read.Result = new ValueReadResult(Variant.From(ByteString.From(bytes)));
                }
                return default;
            }

            public ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes)
            {
                throw new NotSupportedException();
            }
        }

        private static readonly int[] s_externalJsonReads = [-2];
        private static readonly int[] s_externalBudgetOrder = [-2, 1, 2, -1, 3, -1, 4];
        private static readonly int[] s_externalCoalescedOrder = [-3, 1, 2, -1, 3, 4];

        /// <summary>
        /// Verifies that the middleware of the node manager runs outside the middleware of
        /// the node on a Read: manager pre, node pre, source, node post, manager post.
        /// </summary>
        [Test]
        public async Task ManagerMiddlewareRunsOutsideNodeMiddlewareOnReadAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var log = new List<string>();
            BaseDataVariableState variable = await AddVariableAsync(manager, "MiddlewareRead", 1)
                .ConfigureAwait(false);
            variable.ValueSource = new CallbackValueSource((_, _, _) =>
            {
                log.Add("source");
                return new ValueTask<ValueReadResult>(new Variant(7));
            });
            variable.UseMiddleware(new RecordingMiddleware("node", log));
            var recorder = new RecordingMiddleware("manager", log);
            ((AsyncCustomNodeManager)manager).UseMiddleware(recorder);

            try
            {
                (DataValue value, ServiceResult error) = await ReadValueAsync(manager, variable.NodeId)
                    .ConfigureAwait(false);

                Assert.That(ServiceResult.IsGood(error), Is.True);
                Assert.That(value.WrappedValue.GetInt32(), Is.EqualTo(7));
                Assert.That(log, Is.EqualTo(s_readPhases));
            }
            finally
            {
                Assert.That(((AsyncCustomNodeManager)manager).RemoveMiddleware(recorder), Is.True);
            }
        }

        /// <summary>
        /// Verifies that the middleware of the node manager runs outside the middleware of
        /// the node on a Write: manager pre, node pre, source, node post, manager post.
        /// </summary>
        [Test]
        public async Task ManagerMiddlewareRunsOutsideNodeMiddlewareOnWriteAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var log = new List<string>();
            BaseDataVariableState variable = await AddVariableAsync(manager, "MiddlewareWrite", 1)
                .ConfigureAwait(false);
            variable.ValueSource = new CallbackValueSource(null, (_, _, request) =>
            {
                log.Add("source:" + request.Value.GetInt32());
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            });
            variable.UseMiddleware(new RecordingMiddleware("node", log));
            ((AsyncCustomNodeManager)manager).UseMiddleware(new RecordingMiddleware("manager", log));

            ServiceResult error = await WriteValueAsync(manager, variable.NodeId, new Variant(5))
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True, error.ToString());
            Assert.That(log, Is.EqualTo(s_writePhases));
        }

        /// <summary>
        /// Verifies that a middleware of the node manager that rejects a write stops it
        /// before the middleware of the node and the source run.
        /// </summary>
        [Test]
        public async Task ManagerMiddlewareRejectingAWriteSkipsTheNodeAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var log = new List<string>();
            BaseDataVariableState variable = await AddVariableAsync(manager, "MiddlewareReject", 1)
                .ConfigureAwait(false);
            variable.UseMiddleware(new RecordingMiddleware("node", log));
            ((AsyncCustomNodeManager)manager).UseMiddleware(
                new RecordingMiddleware("manager", log, StatusCodes.BadUserAccessDenied));

            ServiceResult error = await WriteValueAsync(manager, variable.NodeId, new Variant(5))
                .ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(log, Is.EqualTo(s_rejectedWritePhases));
            Assert.That(variable.Value, Is.EqualTo(new Variant(1)));
        }

        /// <summary>
        /// Verifies that the pipeline of a node manager starts with the
        /// <see cref="InstrumentRangeMiddleware"/>, which rejects a Value write of an
        /// AnalogItem outside its InstrumentRange and admits one inside it.
        /// </summary>
        [Test]
        public async Task InstrumentRangeMiddlewareRejectsOutOfRangeAnalogItemWritesAsync()
        {
            using ITestNodeManager manager = CreateManager();
            ServerSystemContext context = manager.SystemContext;
            ushort ns = manager.NamespaceIndexes[0];
            var analog = new AnalogItemState(null);
            analog.CreateAsPredefinedNode(context);
            analog.NodeId = new NodeId("RangeChecked", ns);
            analog.BrowseName = new QualifiedName("RangeChecked", ns);
            analog.Value = 5.0;
            analog.DataType = DataTypeIds.Double;
            analog.ValueRank = ValueRanks.Scalar;
            analog.AccessLevel = AccessLevels.CurrentReadOrWrite;
            analog.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            analog.InstrumentRange = new PropertyState<Range>.Implementation<StructureBuilder<Range>>(analog)
            {
                Value = new Range { Low = 0.0, High = 10.0 }
            };
            await manager.AddNodeAsync(context, default, analog).ConfigureAwait(false);

            Assert.That(((AsyncCustomNodeManager)manager).Middleware,
                Has.Count.EqualTo(1).And.Contains(InstrumentRangeMiddleware.Instance));

            ServiceResult tooHigh = await WriteValueAsync(manager, analog.NodeId, new Variant(11.0))
                .ConfigureAwait(false);
            ServiceResult tooLow = await WriteValueAsync(manager, analog.NodeId, new Variant(-0.5))
                .ConfigureAwait(false);
            Assert.That(tooHigh.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(tooLow.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(analog.Value, Is.EqualTo(new Variant(5.0)));

            ServiceResult inRange = await WriteValueAsync(manager, analog.NodeId, new Variant(10.0))
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(inRange), Is.True, inRange.ToString());
            Assert.That(analog.Value, Is.EqualTo(new Variant(10.0)));

            // The range check is the middleware: without it the write is not range checked.
            Assert.That(
                ((AsyncCustomNodeManager)manager).RemoveMiddleware(InstrumentRangeMiddleware.Instance),
                Is.True);
            ServiceResult unchecked_ = await WriteValueAsync(manager, analog.NodeId, new Variant(11.0))
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(unchecked_), Is.True, unchecked_.ToString());
            Assert.That(analog.Value, Is.EqualTo(new Variant(11.0)));
        }

        /// <summary>
        /// Verifies that the Value reads of one Read request of variables with an external
        /// source and no node middleware reach their provider in one batch, in request
        /// order, and that a variable with node middleware is read on its own.
        /// </summary>
        [Test]
        public async Task ExternalValueSourcesAreReadInOneProviderBatchAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var provider = new BatchRecordingProvider();
            BaseDataVariableState first = await AddVariableAsync(manager, "ExternalA", 0).ConfigureAwait(false);
            BaseDataVariableState stored = await AddVariableAsync(manager, "Stored", 3).ConfigureAwait(false);
            BaseDataVariableState second = await AddVariableAsync(manager, "ExternalB", 0).ConfigureAwait(false);
            BaseDataVariableState wrapped = await AddVariableAsync(manager, "ExternalC", 0).ConfigureAwait(false);
            first.ValueSource = new ExternalValueSource(provider, 10);
            second.ValueSource = new ExternalValueSource(provider, 20);
            wrapped.ValueSource = new ExternalValueSource(provider, 30);
            wrapped.UseMiddleware(new RecordingMiddleware("node", []));

            (DataValue[] values, ServiceResult[] errors) = await NodeManagerOperations.ReadAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Read, RequestLifetime.None),
                0,
                [
                new() { NodeId = first.NodeId, AttributeId = Attributes.Value },
                new() { NodeId = stored.NodeId, AttributeId = Attributes.Value },
                new() { NodeId = wrapped.NodeId, AttributeId = Attributes.Value },
                new() { NodeId = second.NodeId, AttributeId = Attributes.Value }
                ]).ConfigureAwait(false);

            Assert.That(errors, Has.Length.EqualTo(4));
            for (int ii = 0; ii < errors.Length; ii++)
            {
                Assert.That(ServiceResult.IsGood(errors[ii]), Is.True, $"{ii}: {errors[ii]}");
            }
            Assert.That(values[0].WrappedValue.GetInt32(), Is.EqualTo(10));
            Assert.That(values[1].WrappedValue.GetInt32(), Is.EqualTo(3));
            Assert.That(values[2].WrappedValue.GetInt32(), Is.EqualTo(30));
            Assert.That(values[3].WrappedValue.GetInt32(), Is.EqualTo(20));
            Assert.That(provider.Batches, Is.EqualTo(new[] { new object[] { 30 }, new object[] { 10, 20 } }),
                "The variable with node middleware is read on its own, the others in one batch.");
        }

        /// <summary>
        /// Verifies that a callback source with only a read delegate stores a written value
        /// in the variable, while reads still come from the delegate.
        /// </summary>
        [Test]
        public async Task CallbackSourceWithOnlyAReadDelegateStoresWritesAsync()
        {
            using ITestNodeManager manager = CreateManager();
            BaseDataVariableState variable = await AddVariableAsync(manager, "ReadOnlyCallback", 1)
                .ConfigureAwait(false);
            int reads = 0;
            variable.ValueSource = new CallbackValueSource((_, _, request) =>
            {
                reads++;
                return new ValueTask<ValueReadResult>(new Variant(request.CachedValue.GetInt32() * 100));
            });

            ServiceResult error = await WriteValueAsync(manager, variable.NodeId, new Variant(4))
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True, error.ToString());
            Assert.That(variable.Value, Is.EqualTo(new Variant(4)));
            Assert.That(variable.ValueSource, Is.InstanceOf<CallbackValueSource>());
            Assert.That(reads, Is.Zero);

            (DataValue value, ServiceResult readError) = await ReadValueAsync(manager, variable.NodeId)
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(readError), Is.True);
            Assert.That(value.WrappedValue.GetInt32(), Is.EqualTo(400));
            Assert.That(reads, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that a failed Value read (a throwing external provider or read callback)
        /// gets no SourceTimestamp, so an aggregate monitored item that samples through the
        /// read reports it as a sampling error, while a value with a Bad StatusCode keeps one.
        /// </summary>
        [Test]
        public async Task FailedValueReadHasNoSourceTimestampAsync()
        {
            using ITestNodeManager manager = CreateManager();
            BaseDataVariableState external = await AddVariableAsync(manager, "ThrowingProvider", 0)
                .ConfigureAwait(false);
            external.ValueSource = new ExternalValueSource(new ThrowingProvider(), 1);
            BaseDataVariableState callback = await AddVariableAsync(manager, "ThrowingCallback", 0)
                .ConfigureAwait(false);
            callback.ValueSource = new CallbackValueSource(
                (_, _, _) => throw new InvalidOperationException("The source failed."));
            BaseDataVariableState bad = await AddVariableAsync(manager, "BadQuality", 0)
                .ConfigureAwait(false);
            bad.ValueSource = new CallbackValueSource((_, _, _) => new ValueTask<ValueReadResult>(
                new ValueReadResult(Variant.Null, StatusCodes.BadSensorFailure, DateTimeUtc.MinValue)));

            (DataValue[] values, ServiceResult[] errors) = await NodeManagerOperations.ReadAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Read, RequestLifetime.None),
                0,
                [
                new() { NodeId = external.NodeId, AttributeId = Attributes.Value },
                new() { NodeId = callback.NodeId, AttributeId = Attributes.Value },
                new() { NodeId = bad.NodeId, AttributeId = Attributes.Value }
                ]).ConfigureAwait(false);

            for (int ii = 0; ii < 2; ii++)
            {
                Assert.That(errors[ii].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError), $"{ii}: {errors[ii]}");
                Assert.That(values[ii].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(values[ii].SourceTimestamp, Is.EqualTo(DateTimeUtc.MinValue),
                    $"{ii}: the failed read got a SourceTimestamp.");
                Assert.That(values[ii].ServerTimestamp, Is.Not.EqualTo(DateTimeUtc.MinValue));
            }
            Assert.That(errors[2].StatusCode, Is.EqualTo(StatusCodes.BadSensorFailure));
            Assert.That(values[2].StatusCode, Is.EqualTo(StatusCodes.BadSensorFailure));
            Assert.That(values[2].SourceTimestamp, Is.Not.EqualTo(DateTimeUtc.MinValue),
                "A value with a Bad StatusCode lost its SourceTimestamp.");
        }

        private static readonly string[] s_readPhases =
            ["manager:reading", "node:reading", "source", "node:read", "manager:read"];

        private static readonly string[] s_writePhases =
            ["manager:writing", "node:writing", "source:5", "node:written", "manager:written"];

        private static readonly string[] s_rejectedWritePhases = ["manager:writing", "manager:written"];

        private static async Task<BaseDataVariableState> AddVariableAsync(
            ITestNodeManager manager,
            string name,
            int value)
        {
            ServerSystemContext context = manager.SystemContext;
            ushort ns = manager.NamespaceIndexes[0];
            var variable = new BaseDataVariableState(null);
            variable.CreateAsPredefinedNode(context);
            variable.NodeId = new NodeId(name, ns);
            variable.BrowseName = new QualifiedName(name, ns);
            variable.Value = value;
            variable.DataType = DataTypeIds.Int32;
            variable.ValueRank = ValueRanks.Scalar;
            variable.AccessLevel = AccessLevels.CurrentReadOrWrite;
            variable.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            await manager.AddNodeAsync(context, default, variable).ConfigureAwait(false);
            return variable;
        }

        private static async Task<(DataValue Value, ServiceResult Error)> ReadValueAsync(
            ITestNodeManager manager,
            NodeId nodeId)
        {
            (DataValue[] values, ServiceResult[] errors) = await NodeManagerOperations.ReadAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Read, RequestLifetime.None),
                0,
                [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }]).ConfigureAwait(false);
            return (values[0], errors[0]);
        }

        private static async Task<ServiceResult> WriteValueAsync(
            ITestNodeManager manager,
            NodeId nodeId,
            Variant value)
        {
            ServiceResult[] errors = await NodeManagerOperations.WriteAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Write, RequestLifetime.None),
                [new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = new DataValue(value) }])
                .ConfigureAwait(false);
            return errors[0];
        }

        /// <summary>
        /// Records the Value phases it observes, and optionally rejects writes.
        /// </summary>
        private sealed class RecordingMiddleware : AttributeMiddleware
        {
            public RecordingMiddleware(string name, List<string> log, StatusCode? rejectWrites = null)
            {
                m_name = name;
                m_log = log;
                m_rejectWrites = rejectWrites;
            }

            public override ServiceResult? OnReading(in AttributeAccess access)
            {
                Record(access, "reading");
                return null;
            }

            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                Record(access, "read");
            }

            public override ServiceResult? OnWriting(in AttributeAccess access, ref DataValue value)
            {
                Record(access, "writing");
                return m_rejectWrites is { } status ? new ServiceResult(status) : null;
            }

            public override void OnWritten(in AttributeAccess access, in DataValue value, ServiceResult result)
            {
                Record(access, "written");
            }

            private void Record(in AttributeAccess access, string phase)
            {
                if (access.AttributeId == Attributes.Value)
                {
                    m_log.Add(m_name + ":" + phase);
                }
            }

            private readonly string m_name;
            private readonly List<string> m_log;
            private readonly StatusCode? m_rejectWrites;
        }

        /// <summary>
        /// Throws on every read.
        /// </summary>
        private sealed class ThrowingProvider : IValueIo
        {
            public ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads)
            {
                throw new InvalidOperationException("The provider failed.");
            }

            public ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes)
            {
                throw new NotSupportedException();
            }
        }

        /// <summary>
        /// Answers each read with its address and records the addresses of each batch.
        /// </summary>
        private sealed class BatchRecordingProvider : IValueIo
        {
            public List<object[]> Batches { get; } = [];

            public ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads)
            {
                var addresses = new object[reads.Length];
                Span<ValueIoRead> span = reads.Span;
                for (int ii = 0; ii < span.Length; ii++)
                {
                    addresses[ii] = span[ii].Address!;
                    span[ii].Result = new ValueReadResult(new Variant((int)span[ii].Address!));
                }
                Batches.Add(addresses);
                return default;
            }

            public ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes)
            {
                throw new NotSupportedException();
            }
        }
    }
}
