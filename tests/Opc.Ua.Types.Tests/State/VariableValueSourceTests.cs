// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.State
{
    /// <summary>
    /// Tests the one value source of a variable (<see cref="BaseVariableState.ValueSource"/>):
    /// the stored value, a callback source and an external source, plus
    /// <see cref="BaseVariableState"/> write validation and the callback context.
    /// </summary>
    [TestFixture]
    [Category("NodeState")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class VariableValueSourceTests
    {
        private static readonly int[] s_array = [1, 2, 3, 4];

        [Test]
        public void StoredIsTheDefaultSourceAndRestoresTheStoredValue()
        {
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            Assert.That(variable.ValueSource, Is.SameAs(VariableValueSource.Stored));
            Assert.That(variable.ValueSource.Kind, Is.EqualTo(ValueSourceKind.Stored));

            variable.ValueSource = VariableValueSource.Callback(
                (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = new Variant(2.0);
                    return ServiceResult.Good;
                });
            Assert.That(variable.ValueSource.Kind, Is.EqualTo(ValueSourceKind.Callback));
            Assert.That(Read(variable).WrappedValue.GetDouble(), Is.EqualTo(2.0));

            variable.ValueSource = VariableValueSource.Stored;
            Assert.That(variable.ValueSource, Is.SameAs(StoredValueSource.Instance));
            Assert.That(Read(variable).WrappedValue.GetDouble(), Is.EqualTo(1.0));
        }

        [Test]
        public async Task StoredSourceReadsAndWritesTheCachedValueAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));

            ServiceResult write = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(5.0))).ConfigureAwait(false);
            (ServiceResult read, DataValue value) = await variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue()).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(write), Is.True);
            Assert.That(ServiceResult.IsGood(read), Is.True);
            Assert.That(value.WrappedValue.GetDouble(), Is.EqualTo(5.0));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(5.0));
        }

        [Test]
        public void SynchronousReadHandlerSeesTheCachedValueAndTheFrameworkAppliesTheIndexRange()
        {
            BaseDataVariableState variable = CreateArrayVariable();
            Variant seen = Variant.Null;
            variable.ValueSource = VariableValueSource.Callback(
                (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    seen = value;
                    int[] doubled = [10, 20, 30, 40];
                    value = Variant.From(doubled);
                    return ServiceResult.Good;
                });

            DataValue result = Read(variable, NumericRange.Parse("1:2"));

            Assert.That(seen.GetInt32Array(), Is.EqualTo(s_array.ToArrayOf()), "The handler starts from the cache.");
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);
            int[] expected = [20, 30];
            Assert.That(result.WrappedValue.GetInt32Array(), Is.EqualTo(expected.ToArrayOf()));
        }

        [Test]
        public void ReadCallbackThatAppliedTheIndexRangeIsNotSlicedAgain()
        {
            BaseDataVariableState variable = CreateArrayVariable();
            NumericRange observed = NumericRange.Null;
            variable.ValueSource = new CallbackValueSource((_, _, request) =>
            {
                observed = request.IndexRange;
                int[] slice = [7];
                return new ValueTask<ValueReadResult>(
                    new ValueReadResult(Variant.From(slice)) { IndexRangeApplied = true });
            });

            DataValue result = Read(variable, NumericRange.Parse("3"));

            Assert.That(observed.ToString(), Is.EqualTo("3"));
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);
            int[] expected = [7];
            Assert.That(result.WrappedValue.GetInt32Array(), Is.EqualTo(expected.ToArrayOf()));
        }

        [Test]
        public void ReadCallbackStatusAndTimestampReplaceTheCachedOnes()
        {
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            var timestamp = new DateTimeUtc(2026, 2, 3, 4, 5, 6);
            variable.ValueSource = new CallbackValueSource((_, _, _) =>
                new ValueTask<ValueReadResult>(
                    new ValueReadResult(new Variant(3.0), Ua.StatusCodes.UncertainLastUsableValue, timestamp)));

            DataValue result = Read(variable);

            Assert.That(result.StatusCode, Is.EqualTo(Ua.StatusCodes.UncertainLastUsableValue));
            Assert.That(result.SourceTimestamp, Is.EqualTo(timestamp));
            Assert.That(result.WrappedValue.GetDouble(), Is.EqualTo(3.0));
        }

        [Test]
        public void ReadCallbackErrorIsReturnedWithoutAValue()
        {
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            variable.ValueSource = new CallbackValueSource((_, _, _) =>
                new ValueTask<ValueReadResult>(ValueReadResult.FromError(Ua.StatusCodes.BadDeviceFailure)));

            DataValue result = Read(variable);

            Assert.That(result.StatusCode, Is.EqualTo(Ua.StatusCodes.BadDeviceFailure));
            Assert.That(result.WrappedValue.IsNull, Is.True);
        }

        [Test]
        public async Task SynchronousReadOfAPendingAsyncSourceReturnsBadNotSupportedAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            variable.ValueSource = new CallbackValueSource(async (_, _, _) =>
            {
                await release.Task.ConfigureAwait(false);
                return new ValueReadResult(new Variant(9.0));
            });

            var value = new DataValue();
            ServiceResult result = variable.ReadAttribute(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, ref value);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported),
                "A synchronous read must not block on an asynchronous source.");

            Task<(ServiceResult, DataValue)> pending = variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue()).AsTask();
            release.SetResult(true);
            (ServiceResult asyncResult, DataValue asyncValue) =
                await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(asyncResult), Is.True);
            Assert.That(asyncValue.WrappedValue.GetDouble(), Is.EqualTo(9.0));
        }

        [Test]
        public async Task SynchronousWriteOfAPendingAsyncSourceReturnsBadNotSupportedAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            variable.ValueSource = new CallbackValueSource(
                null,
                async (_, _, _) =>
                {
                    await release.Task.ConfigureAwait(false);
                    return new AttributeWriteResult(ServiceResult.Good);
                });

            ServiceResult result = variable.WriteAttribute(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(2.0)));

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(1.0));
            release.SetResult(true);
            await Task.Delay(200).ConfigureAwait(false);
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(1.0),
                "A write reported as failed must not be committed when the abandoned source completes later.");
        }

        [Test]
        public void SynchronousSourcesWorkThroughTheSynchronousApi()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            int reads = 0;
            int writes = 0;
            variable.ValueSource = VariableValueSource.Callback(
                (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    reads++;
                    return ServiceResult.Good;
                },
                (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    writes++;
                    return ServiceResult.Good;
                });

            ServiceResult write = variable.WriteAttribute(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(4.0)));
            DataValue read = Read(variable);

            Assert.That(ServiceResult.IsGood(write), Is.True);
            Assert.That(read.WrappedValue.GetDouble(), Is.EqualTo(4.0));
            Assert.That(reads, Is.EqualTo(1));
            Assert.That(writes, Is.EqualTo(1));
        }

        [Test]
        public async Task WriteHandlerCanChangeTheStoredValueAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            variable.ValueSource = VariableValueSource.Callback(
                null,
                (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = new Variant(Math.Min(value.GetDouble(), 10.0));
                    return ServiceResult.Good;
                });

            ServiceResult result = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(42.0))).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(10.0));
        }

        [Test]
        public async Task WriteHandlerReturningBadRejectsTheWriteAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            variable.ValueSource = VariableValueSource.Callback(
                null,
                (NodeCallbackContext _, BaseVariableState _, ref Variant _) => StatusCodes.BadOutOfRange);

            ServiceResult result = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(42.0))).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(1.0));
        }

        [Test]
        public async Task WriteCallbackCanStoreADifferentValueOrOwnTheCacheAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            variable.ValueSource = new CallbackValueSource(null, (_, _, request) =>
                new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good)
                {
                    ValueToStore = new Variant(request.Value.GetDouble() * 2)
                }));

            ServiceResult stored = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(3.0))).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(stored), Is.True);
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(6.0));

            variable.ValueSource = new CallbackValueSource(null, (_, _, _) =>
                new ValueTask<AttributeWriteResult>(
                    new AttributeWriteResult(ServiceResult.Good) { SuppressCacheUpdate = true }));
            ServiceResult owned = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(8.0))).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(owned), Is.True);
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(6.0));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task IndexRangeWritesReachOnlyCallbacksThatSupportThemAsync(bool supported)
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateArrayVariable();
            int calls = 0;
            variable.ValueSource = new CallbackValueSource(null, (_, _, _) =>
            {
                calls++;
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            })
            {
                SupportsIndexRangeWrites = supported
            };
            int[] slice = [9];

            ServiceResult result = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Parse("1"), new DataValue(Variant.From(slice)))
                .ConfigureAwait(false);

            if (supported)
            {
                int[] merged = [1, 9, 3, 4];
                Assert.That(ServiceResult.IsGood(result), Is.True);
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(variable.Value.GetInt32Array(), Is.EqualTo(merged.ToArrayOf()));
            }
            else
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadWriteNotSupported));
                Assert.That(calls, Is.Zero);
                Assert.That(variable.Value.GetInt32Array(), Is.EqualTo(s_array.ToArrayOf()));
            }
        }

        [Test]
        public async Task ExternalSourceReadsAndWritesThroughTheProviderWithTheAddressAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            var provider = new RecordingProvider { Value = new Variant(11.0) };
            object address = "plc:DB1.DBD0";
            variable.ValueSource = VariableValueSource.External(provider, address);
            Assert.That(variable.ValueSource.Kind, Is.EqualTo(ValueSourceKind.External));

            (ServiceResult read, DataValue value) = await variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue()).ConfigureAwait(false);
            ServiceResult write = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(12.0))).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(read), Is.True);
            Assert.That(value.WrappedValue.GetDouble(), Is.EqualTo(11.0));
            Assert.That(ServiceResult.IsGood(write), Is.True);
            Assert.That(provider.Addresses, Has.Count.EqualTo(2).And.All.SameAs(address));
            Assert.That(provider.Variables, Has.All.SameAs(variable));
            Assert.That(provider.Written.GetDouble(), Is.EqualTo(12.0));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(12.0));
        }

        [Test]
        public async Task ExternalSourceWithoutAResultReportsWaitingForInitialDataAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            variable.ValueSource = VariableValueSource.External(new RecordingProvider { SetResult = false });

            (ServiceResult read, _) = await variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue()).ConfigureAwait(false);

            Assert.That(read.StatusCode, Is.EqualTo(StatusCodes.BadWaitingForInitialData));
        }

        [Test]
        public async Task ValidateValueWriteRunsForEverySourceAfterTheTypeCheckAsync()
        {
            SystemContext context = CreateContext();
            var variable = new ValidatingVariableState
            {
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = new Variant(1.0)
            };
            int sourceWrites = 0;
            variable.ValueSource = new CallbackValueSource(null, (_, _, _) =>
            {
                sourceWrites++;
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            });

            ServiceResult typeMismatch = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant("text"))).ConfigureAwait(false);
            Assert.That(typeMismatch.StatusCode, Is.EqualTo(StatusCodes.BadTypeMismatch));
            Assert.That(variable.Validations, Is.Zero, "Validation runs after the type check.");

            ServiceResult rejected = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(100.0))).ConfigureAwait(false);
            Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(sourceWrites, Is.Zero, "A rejected value never reaches the source.");

            ServiceResult rejectedSync = variable.WriteAttribute(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(100.0)));
            Assert.That(rejectedSync.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));

            ServiceResult accepted = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(5.0))).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(accepted), Is.True);
            Assert.That(sourceWrites, Is.EqualTo(1));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(5.0));
            Assert.That(variable.Validations, Is.EqualTo(3));

            variable.ValueSource = VariableValueSource.Stored;
            ServiceResult storedRejected = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(50.0))).ConfigureAwait(false);
            Assert.That(storedRejected.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(5.0));
        }

        [Test]
        public async Task CallbackContextCarriesTheSystemContextAndTheCancellationTokenAsync()
        {
            SystemContext context = CreateContext();
            context.UserId = "operator";
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            using var cancellation = new CancellationTokenSource();
            NodeCallbackContext readContext = default;
            NodeCallbackContext writeContext = default;
            variable.ValueSource = new CallbackValueSource(
                (callContext, _, request) =>
                {
                    readContext = callContext;
                    return new ValueTask<ValueReadResult>(new ValueReadResult(request.CachedValue));
                },
                (callContext, _, _) =>
                {
                    writeContext = callContext;
                    return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
                });

            _ = await variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue(), cancellation.Token)
                .ConfigureAwait(false);
            _ = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(2.0)), cancellation.Token)
                .ConfigureAwait(false);

            foreach (NodeCallbackContext callContext in new[] { readContext, writeContext })
            {
                Assert.That(callContext.SystemContext, Is.SameAs(context));
                Assert.That(callContext.CancellationToken, Is.EqualTo(cancellation.Token));
                Assert.That(callContext.OperationContext, Is.SameAs(context));
                Assert.That(callContext.UserId, Is.EqualTo("operator"));
                Assert.That(callContext.NamespaceUris, Is.SameAs(context.NamespaceUris));
                Assert.That(callContext.TypeTable, Is.SameAs(context.TypeTable));
            }

            using var other = new CancellationTokenSource();
            NodeCallbackContext rebound = readContext.WithCancellation(other.Token);
            Assert.That(rebound.SystemContext, Is.SameAs(context));
            Assert.That(rebound.CancellationToken, Is.EqualTo(other.Token));
            Assert.Throws<ArgumentNullException>(() => _ = new NodeCallbackContext(null!));
        }

        [Test]
        public async Task OnReadAndOnWriteCombineIntoOneCallbackSourceAsync()
        {
            SystemContext context = CreateContext();
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            Variant written = Variant.Null;

            Assert.That(variable.OnRead((_, _, ref value) =>
            {
                value = new Variant(2.0);
                return ServiceResult.Good;
            }), Is.SameAs(variable));
            variable.OnWrite((_, _, ref value) =>
            {
                written = value;
                return ServiceResult.Good;
            });

            Assert.That(variable.ValueSource, Is.InstanceOf<CallbackValueSource>());
            var source = (CallbackValueSource)variable.ValueSource;
            Assert.That(source.Read, Is.Not.Null);
            Assert.That(source.Write, Is.Not.Null);
            Assert.That(Read(variable).WrappedValue.GetDouble(), Is.EqualTo(2.0));
            ServiceResult write = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(5.0))).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(write), Is.True);
            Assert.That(written.GetDouble(), Is.EqualTo(5.0));
        }

        [Test]
        public void OnReadReplacesTheReaderAndKeepsTheWriter()
        {
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            ValueWriteCallback writer = static (_, _, _) =>
                new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            variable.ValueSource = new CallbackValueSource(
                static (_, _, _) => new ValueTask<ValueReadResult>(new ValueReadResult(new Variant(2.0))),
                writer)
            {
                SupportsIndexRangeWrites = true
            };

            variable.OnRead(static (_, _, _) => new ValueTask<ValueReadResult>(new ValueReadResult(new Variant(3.0))));

            var source = (CallbackValueSource)variable.ValueSource;
            Assert.That(source.Write, Is.SameAs(writer));
            Assert.That(source.SupportsIndexRangeWrites, Is.True);
            Assert.That(Read(variable).WrappedValue.GetDouble(), Is.EqualTo(3.0));
        }

        [Test]
        public void OnReadAndOnWriteRejectAnExternalSourceAndNullArguments()
        {
            BaseDataVariableState variable = CreateVariable(new Variant(1.0));
            var external = VariableValueSource.External(new RecordingProvider());
            variable.ValueSource = external;

            Assert.Throws<InvalidOperationException>(() => variable.OnRead((_, _, ref value) => ServiceResult.Good));
            Assert.Throws<InvalidOperationException>(() => variable.OnWrite((_, _, ref value) => ServiceResult.Good));
            Assert.That(variable.ValueSource, Is.SameAs(external));
            Assert.Throws<ArgumentNullException>(() => variable.OnRead((ValueReadHandler)null!));
            Assert.Throws<ArgumentNullException>(() => variable.OnWrite((ValueWriteCallback)null!));
            Assert.Throws<ArgumentNullException>(
                () => ((BaseDataVariableState)null!).OnRead((_, _, ref value) => ServiceResult.Good));
        }

        private static DataValue Read(BaseVariableState variable, NumericRange indexRange = default)
        {
            var value = new DataValue();
            ServiceResult result = variable.ReadAttribute(
                CreateContext(), Attributes.Value, indexRange, QualifiedName.Null, ref value);
            Assert.That(result, Is.Not.Null);
            return value;
        }

        private static SystemContext CreateContext()
        {
            var namespaces = new NamespaceTable();
            return new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = namespaces,
                TypeTable = new TypeTable(namespaces)
            };
        }

        private static BaseDataVariableState CreateVariable(Variant value)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = new NodeId("Value", 0),
                BrowseName = new QualifiedName("Value", 0),
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = value,
                StatusCode = StatusCodes.Good
            };
        }

        private static BaseDataVariableState CreateArrayVariable()
        {
            return new BaseDataVariableState(null)
            {
                NodeId = new NodeId("Array", 0),
                BrowseName = new QualifiedName("Array", 0),
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.OneDimension,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = Variant.From(s_array),
                StatusCode = StatusCodes.Good
            };
        }

        /// <summary>
        /// A variable that rejects values above 10.
        /// </summary>
        private sealed class ValidatingVariableState : BaseDataVariableState
        {
            public ValidatingVariableState()
                : base(null)
            {
            }

            public int Validations { get; private set; }

            protected override AttributeWriteResult ValidateValueWrite(
                ISystemContext context,
                NumericRange indexRange,
                Variant value)
            {
                Validations++;
                return value.GetDouble() > 10.0
                    ? new AttributeWriteResult(StatusCodes.BadOutOfRange)
                    : new AttributeWriteResult(ServiceResult.Good);
            }
        }

        /// <summary>
        /// An external value provider that records each batch.
        /// </summary>
        private sealed class RecordingProvider : IExternalValueProvider
        {
            public Variant Value { get; set; }

            public bool SetResult { get; set; } = true;

            public Variant Written { get; private set; }

            public List<object?> Addresses { get; } = [];

            public List<BaseVariableState> Variables { get; } = [];

            public ValueTask ReadAsync(NodeCallbackContext context, Memory<ExternalValueRead> reads)
            {
                Span<ExternalValueRead> span = reads.Span;
                for (int ii = 0; ii < span.Length; ii++)
                {
                    Addresses.Add(span[ii].Address);
                    Variables.Add(span[ii].Variable);
                    if (SetResult)
                    {
                        span[ii].Result = new ValueReadResult(Value);
                    }
                }
                return default;
            }

            public ValueTask WriteAsync(NodeCallbackContext context, Memory<ExternalValueWrite> writes)
            {
                Span<ExternalValueWrite> span = writes.Span;
                for (int ii = 0; ii < span.Length; ii++)
                {
                    Addresses.Add(span[ii].Address);
                    Variables.Add(span[ii].Variable);
                    Written = span[ii].Request.Value;
                    span[ii].Result = new AttributeWriteResult(ServiceResult.Good);
                }
                return default;
            }
        }
    }
}
