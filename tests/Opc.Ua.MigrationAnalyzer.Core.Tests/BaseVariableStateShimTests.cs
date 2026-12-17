// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Tests;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class BaseVariableStateShimTests
    {
        [Test]
        public async Task OnSimpleReadValueReplacesTheReadValueAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            variable.OnSimpleReadValue = (ISystemContext context, NodeState node, ref Variant value) =>
            {
                value = Variant.From(42);
                return ServiceResult.Good;
            };

            DataValue read = await ReadAsync(variable).ConfigureAwait(false);

            Assert.That(read.WrappedValue, Is.EqualTo(Variant.From(42)));
            Assert.That(variable.ValueSource, Is.InstanceOf<CallbackValueSource>());
        }

        [Test]
        public async Task OnSimpleWriteValueCanChangeTheStoredValueAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            variable.OnSimpleWriteValue = (ISystemContext context, NodeState node, ref Variant value) =>
            {
                value = Variant.From(value.GetInt32() * 2);
                return ServiceResult.Good;
            };

            ServiceResult result = await WriteAsync(variable, 21).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result + " " + result.AdditionalInfo + " " + result.InnerResult);
            Assert.That(variable.WrappedValue, Is.EqualTo(Variant.From(42)));
        }

        [Test]
        public async Task OnReadValueReturnsStatusCodeAndTimestampAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            var timestamp = new DateTimeUtc(2026, 1, 2, 3, 4, 5);
            variable.OnReadValue = (
                ISystemContext context,
                NodeState node,
                NumericRange indexRange,
                QualifiedName dataEncoding,
                ref Variant value,
                ref StatusCode statusCode,
                ref DateTimeUtc sourceTimestamp) =>
            {
                value = Variant.From(7);
                statusCode = StatusCodes.UncertainLastUsableValue;
                sourceTimestamp = timestamp;
                return ServiceResult.Good;
            };

            DataValue read = await ReadAsync(variable).ConfigureAwait(false);

            Assert.That(read.WrappedValue, Is.EqualTo(Variant.From(7)));
            Assert.That(read.StatusCode, Is.EqualTo((StatusCode)StatusCodes.UncertainLastUsableValue));
            Assert.That(read.SourceTimestamp, Is.EqualTo(timestamp));
        }

        [Test]
        public async Task AsyncReadSlotTakesPrecedenceOverSyncSlotAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            variable.OnSimpleReadValue = (ISystemContext context, NodeState node, ref Variant value) =>
            {
                value = Variant.From(1);
                return ServiceResult.Good;
            };
            variable.OnSimpleReadValueAsync = (context, node, ct) =>
                new ValueTask<AttributeSimpleReadResult>(
                    new AttributeSimpleReadResult(ServiceResult.Good, Variant.From(2)));

            DataValue read = await ReadAsync(variable).ConfigureAwait(false);

            Assert.That(read.WrappedValue, Is.EqualTo(Variant.From(2)));
            Assert.That(variable.OnSimpleReadValue, Is.Not.Null);
        }

        [Test]
        public async Task ReadAndWriteSlotsCombineAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            Variant written = Variant.Null;
            variable.OnSimpleReadValue = (ISystemContext context, NodeState node, ref Variant value) =>
            {
                value = Variant.From(5);
                return ServiceResult.Good;
            };
            variable.OnSimpleWriteValueAsync = (context, node, value, ct) =>
            {
                written = value;
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            };

            ServiceResult result = await WriteAsync(variable, 9).ConfigureAwait(false);
            DataValue read = await ReadAsync(variable).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result + " " + result.AdditionalInfo + " " + result.InnerResult);
            Assert.That(written, Is.EqualTo(Variant.From(9)));
            Assert.That(read.WrappedValue, Is.EqualTo(Variant.From(5)));
        }

        [Test]
        public void ClearingEverySlotRestoresTheStoredSource()
        {
            BaseDataVariableState variable = CreateVariable(1);
            NodeValueSimpleEventHandler handler = (ISystemContext context, NodeState node, ref Variant value) =>
                ServiceResult.Good;
            variable.OnSimpleReadValue = handler;

            Assert.That(variable.OnSimpleReadValue, Is.SameAs(handler));

            variable.OnSimpleReadValue = null;

            Assert.That(variable.ValueSource, Is.SameAs(VariableValueSource.Stored));
            Assert.That(variable.OnSimpleReadValue, Is.Null);
        }

        [Test]
        public void CompoundAssignmentCombinesHandlers()
        {
            BaseDataVariableState variable = CreateVariable(1);
            int calls = 0;
            NodeValueSimpleEventHandler handler = (ISystemContext context, NodeState node, ref Variant value) =>
            {
                calls++;
                return ServiceResult.Good;
            };

            variable.OnSimpleReadValue += handler;
            variable.OnSimpleReadValue += handler;
            Variant value = Variant.Null;
            variable.OnSimpleReadValue!(null!, variable, ref value);
            variable.OnSimpleReadValue -= handler;
            variable.OnSimpleReadValue -= handler;

            Assert.That(calls, Is.EqualTo(2));
            Assert.That(variable.ValueSource, Is.SameAs(VariableValueSource.Stored));
        }

        [Test]
        public void AssigningValueSourceDiscardsTheSlots()
        {
            BaseDataVariableState variable = CreateVariable(1);
            variable.OnSimpleReadValue = (ISystemContext context, NodeState node, ref Variant value) =>
                ServiceResult.Good;
            variable.OnSimpleWriteValue = (ISystemContext context, NodeState node, ref Variant value) =>
                ServiceResult.Good;

            variable.ValueSource = VariableValueSource.Stored;
            variable.OnSimpleReadValue = (ISystemContext context, NodeState node, ref Variant value) =>
                ServiceResult.Good;

            Assert.That(variable.OnSimpleWriteValue, Is.Null);
            Assert.That(((CallbackValueSource)variable.ValueSource).Write, Is.Null);
        }

        [Test]
        public async Task OnWriteValueStoresStatusCodeAndTimestampAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            var timestamp = new DateTimeUtc(2026, 1, 2, 3, 4, 5);
            variable.OnWriteValue = (
                ISystemContext context,
                NodeState node,
                NumericRange indexRange,
                QualifiedName dataEncoding,
                ref Variant value,
                ref StatusCode statusCode,
                ref DateTimeUtc sourceTimestamp) =>
            {
                value = Variant.From(value.GetInt32() + 1);
                statusCode = StatusCodes.UncertainLastUsableValue;
                sourceTimestamp = timestamp;
                return ServiceResult.Good;
            };

            ServiceResult result = await WriteAsync(variable, 9).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.Multiple(() =>
            {
                Assert.That(variable.WrappedValue, Is.EqualTo(Variant.From(10)));
                Assert.That(variable.StatusCode, Is.EqualTo((StatusCode)StatusCodes.UncertainLastUsableValue));
                Assert.That(variable.Timestamp, Is.EqualTo(timestamp));
                Assert.That(((CallbackValueSource)variable.ValueSource).SupportsIndexRangeWrites, Is.True);
            });
        }

        [Test]
        public async Task OnWriteValueBadResultRejectsTheWriteAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            variable.OnWriteValue = (
                ISystemContext context,
                NodeState node,
                NumericRange indexRange,
                QualifiedName dataEncoding,
                ref Variant value,
                ref StatusCode statusCode,
                ref DateTimeUtc sourceTimestamp) => StatusCodes.BadOutOfRange;

            ServiceResult result = await WriteAsync(variable, 9).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadOutOfRange));
            Assert.That(variable.WrappedValue, Is.EqualTo(Variant.From(1)));
        }

        [Test]
        public async Task OnReadValueAsyncReturnsStatusCodeAndTimestampAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            var timestamp = new DateTimeUtc(2026, 1, 2, 3, 4, 5);
            variable.OnReadValueAsync = (context, node, indexRange, dataEncoding, ct) =>
                new ValueTask<AttributeReadResult>(new AttributeReadResult(
                    ServiceResult.Good, Variant.From(3), StatusCodes.UncertainLastUsableValue, timestamp));

            DataValue read = await ReadAsync(variable).ConfigureAwait(false);

            Assert.That(read.WrappedValue, Is.EqualTo(Variant.From(3)));
            Assert.That(read.StatusCode, Is.EqualTo((StatusCode)StatusCodes.UncertainLastUsableValue));
            Assert.That(read.SourceTimestamp, Is.EqualTo(timestamp));
        }

        [Test]
        public async Task OnReadValueAsyncWithoutTimestampUsesTheCurrentTimeAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            DateTimeUtc before = DateTimeUtc.Now;
            variable.OnReadValueAsync = (context, node, indexRange, dataEncoding, ct) =>
                new ValueTask<AttributeReadResult>(new AttributeReadResult(
                    ServiceResult.Good, Variant.From(3), StatusCodes.Good, DateTimeUtc.MinValue));

            DataValue read = await ReadAsync(variable).ConfigureAwait(false);

            Assert.That(read.SourceTimestamp, Is.GreaterThanOrEqualTo(before));
        }

        [Test]
        public async Task OnReadValueAsyncBadResultFailsTheReadAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            variable.OnReadValueAsync = (context, node, indexRange, dataEncoding, ct) =>
                new ValueTask<AttributeReadResult>(new AttributeReadResult(
                    StatusCodes.BadNotReadable, Variant.Null, StatusCodes.Good, DateTimeUtc.MinValue));

            (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                CreateContext(),
                Attributes.Value,
                NumericRange.Null,
                QualifiedName.Null,
                new DataValue(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(
                ServiceResult.IsBad(result) || StatusCode.IsBad(value.StatusCode),
                Is.True,
                result + " / " + value.StatusCode);
        }

        [Test]
        public async Task OnWriteValueAsyncReceivesTheValueAsync()
        {
            BaseDataVariableState variable = CreateVariable(1);
            Variant written = Variant.Null;
            variable.OnWriteValueAsync = (context, node, indexRange, value, ct) =>
            {
                written = value;
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            };

            ServiceResult result = await WriteAsync(variable, 9).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(written, Is.EqualTo(Variant.From(9)));
            Assert.That(((CallbackValueSource)variable.ValueSource).SupportsIndexRangeWrites, Is.True);
        }

        [Test]
        public void EverySlotReturnsTheAssignedHandler()
        {
            BaseDataVariableState variable = CreateVariable(1);
            NodeValueEventHandler read = (
                ISystemContext context,
                NodeState node,
                NumericRange indexRange,
                QualifiedName dataEncoding,
                ref Variant value,
                ref StatusCode statusCode,
                ref DateTimeUtc sourceTimestamp) => ServiceResult.Good;
            NodeValueEventHandler write = (
                ISystemContext context,
                NodeState node,
                NumericRange indexRange,
                QualifiedName dataEncoding,
                ref Variant value,
                ref StatusCode statusCode,
                ref DateTimeUtc sourceTimestamp) => ServiceResult.Good;
            NodeValueEventHandlerAsync readAsync = (context, node, indexRange, dataEncoding, ct) =>
                new ValueTask<AttributeReadResult>(default(AttributeReadResult));
            NodeValueSimpleEventHandlerAsync simpleReadAsync = (context, node, ct) =>
                new ValueTask<AttributeSimpleReadResult>(default(AttributeSimpleReadResult));
            NodeValueWriteEventHandlerAsync writeAsync = (context, node, indexRange, value, ct) =>
                new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            NodeValueSimpleWriteEventHandlerAsync simpleWriteAsync = (context, node, value, ct) =>
                new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));

            variable.OnReadValue = read;
            variable.OnWriteValue = write;
            variable.OnReadValueAsync = readAsync;
            variable.OnSimpleReadValueAsync = simpleReadAsync;
            variable.OnWriteValueAsync = writeAsync;
            variable.OnSimpleWriteValueAsync = simpleWriteAsync;

            Assert.Multiple(() =>
            {
                Assert.That(variable.OnReadValue, Is.SameAs(read));
                Assert.That(variable.OnWriteValue, Is.SameAs(write));
                Assert.That(variable.OnReadValueAsync, Is.SameAs(readAsync));
                Assert.That(variable.OnSimpleReadValueAsync, Is.SameAs(simpleReadAsync));
                Assert.That(variable.OnWriteValueAsync, Is.SameAs(writeAsync));
                Assert.That(variable.OnSimpleWriteValueAsync, Is.SameAs(simpleWriteAsync));
            });
        }

        [Test]
        public void NullVariableThrows()
        {
            BaseVariableState variable = null!;

            Assert.Throws<System.ArgumentNullException>(() => _ = variable.OnSimpleReadValue);
            Assert.Throws<System.ArgumentNullException>(() => variable.OnSimpleReadValue = null);
        }

        private static BaseDataVariableState CreateVariable(int value)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = new NodeId(1000),
                BrowseName = new QualifiedName("Variable"),
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                WrappedValue = Variant.From(value)
            };
        }

        private static async Task<DataValue> ReadAsync(BaseVariableState variable)
        {
            (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                CreateContext(),
                Attributes.Value,
                NumericRange.Null,
                QualifiedName.Null,
                new DataValue(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(ServiceResult.IsBad(result), Is.False, result.ToString());
            return value;
        }

        private static ValueTask<ServiceResult> WriteAsync(BaseVariableState variable, int value)
        {
            return variable.WriteAttributeAsync(
                CreateContext(),
                Attributes.Value,
                NumericRange.Null,
                new DataValue(Variant.From(value)),
                CancellationToken.None);
        }

        private static SystemContext CreateContext()
        {
            var namespaceUris = new NamespaceTable();
            return new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = namespaceUris,
                TypeTable = new TypeTable(namespaceUris)
            };
        }
    }
}
