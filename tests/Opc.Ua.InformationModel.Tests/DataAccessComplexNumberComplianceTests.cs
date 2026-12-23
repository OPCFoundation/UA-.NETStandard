// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for reading, writing and monitoring the
    /// ComplexNumberType and DoubleComplexNumberType variables of the reference
    /// server (Part 8 5.6.5 and 5.6.6). The type definitions are covered by
    /// <see cref="DataAccessAnalogComplianceTests"/>.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    [Category("Conformance")]
    [Category("DataAccessComplexNumberCompliance")]
    public class DataAccessComplexNumberComplianceTests : DataAccessComplianceTestBase
    {
        private NodeId FloatNode => Ref("DataAccess_ComplexNumber_Float");

        private NodeId DoubleNode => Ref("DataAccess_ComplexNumber_Double");

        [SetUp]
        public async Task ResetValuesAsync()
        {
            await WriteFloatAsync(1.5f, -2.5f).ConfigureAwait(false);
            await WriteDoubleAsync(1.5, -2.5).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access Complex Number | 001")]
        public async Task ReadComplexNumberAsync()
        {
            DataValue dataType = await ReadAsync(FloatNode, Attributes.DataType).ConfigureAwait(false);
            Assert.That(dataType.WrappedValue.GetNodeId(), Is.EqualTo(DataTypeIds.ComplexNumberType));
            await AssertFloatAsync(1.5f, -2.5f).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access Complex Number | 002")]
        public async Task WriteRealPartOfComplexNumberAsync()
        {
            await WriteFloatAsync(12.25f, -2.5f).ConfigureAwait(false);
            await AssertFloatAsync(12.25f, -2.5f).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access Complex Number | 003")]
        public async Task WriteImaginaryPartOfComplexNumberAsync()
        {
            await WriteFloatAsync(1.5f, 7.75f).ConfigureAwait(false);
            await AssertFloatAsync(1.5f, 7.75f).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access Complex Number | 004")]
        public async Task WriteBothPartsOfComplexNumberAsync()
        {
            await WriteFloatAsync(-3.5f, 4.5f).ConfigureAwait(false);
            await AssertFloatAsync(-3.5f, 4.5f).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access Complex Number | 005")]
        public async Task ComplexNumberChangeIsPublishedAsync()
        {
            Variant published = await WriteAndPublishAsync(
                FloatNode,
                Variant.FromStructure(new ComplexNumberType { Real = 21.5f, Imaginary = -22.5f }))
                .ConfigureAwait(false);
            Assert.That(published.TryGetStructure<ComplexNumberType>(out ComplexNumberType? value), Is.True);
            Assert.That(value!.Real, Is.EqualTo(21.5f));
            Assert.That(value.Imaginary, Is.EqualTo(-22.5f));
        }

        [Test]
        [Property("Compliance", "Data Access Complex Number | 006")]
        public async Task WriteBoundsOfComplexNumberAsync()
        {
            (float Real, float Imaginary)[] bounds =
            [
                (float.MinValue, float.MaxValue),
                (float.MaxValue, float.MinValue),
                (float.NaN, 0),
                (0, float.NaN)
            ];
            foreach ((float real, float imaginary) in bounds)
            {
                await WriteFloatAsync(real, imaginary).ConfigureAwait(false);
                await AssertFloatAsync(real, imaginary).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access DoubleComplex Number | 001")]
        public async Task ReadDoubleComplexNumberAsync()
        {
            DataValue dataType = await ReadAsync(DoubleNode, Attributes.DataType).ConfigureAwait(false);
            Assert.That(dataType.WrappedValue.GetNodeId(), Is.EqualTo(DataTypeIds.DoubleComplexNumberType));
            await AssertDoubleAsync(1.5, -2.5).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access DoubleComplex Number | 002")]
        public async Task WriteRealPartOfDoubleComplexNumberAsync()
        {
            await WriteDoubleAsync(12.25, -2.5).ConfigureAwait(false);
            await AssertDoubleAsync(12.25, -2.5).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access DoubleComplex Number | 003")]
        public async Task WriteImaginaryPartOfDoubleComplexNumberAsync()
        {
            await WriteDoubleAsync(1.5, 7.75).ConfigureAwait(false);
            await AssertDoubleAsync(1.5, 7.75).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access DoubleComplex Number | 004")]
        public async Task WriteBothPartsOfDoubleComplexNumberAsync()
        {
            await WriteDoubleAsync(-3.5, 4.5).ConfigureAwait(false);
            await AssertDoubleAsync(-3.5, 4.5).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access DoubleComplex Number | 005")]
        public async Task DoubleComplexNumberChangeIsPublishedAsync()
        {
            Variant published = await WriteAndPublishAsync(
                DoubleNode,
                Variant.FromStructure(new DoubleComplexNumberType { Real = 21.5, Imaginary = -22.5 }))
                .ConfigureAwait(false);
            Assert.That(
                published.TryGetStructure<DoubleComplexNumberType>(out DoubleComplexNumberType? value), Is.True);
            Assert.That(value!.Real, Is.EqualTo(21.5));
            Assert.That(value.Imaginary, Is.EqualTo(-22.5));
        }

        [Test]
        [Property("Compliance", "Data Access DoubleComplex Number | 006")]
        public async Task WriteBoundsOfDoubleComplexNumberAsync()
        {
            (double Real, double Imaginary)[] bounds =
            [
                (double.MinValue, double.MaxValue),
                (double.MaxValue, double.MinValue),
                (double.NaN, 0),
                (0, double.NaN)
            ];
            foreach ((double real, double imaginary) in bounds)
            {
                await WriteDoubleAsync(real, imaginary).ConfigureAwait(false);
                await AssertDoubleAsync(real, imaginary).ConfigureAwait(false);
            }
        }

        private async Task WriteFloatAsync(float real, float imaginary)
        {
            StatusCode status = await WriteAsync(
                FloatNode,
                Variant.FromStructure(new ComplexNumberType { Real = real, Imaginary = imaginary }))
                .ConfigureAwait(false);
            Assert.That(status, Is.EqualTo(StatusCodes.Good));
        }

        private async Task WriteDoubleAsync(double real, double imaginary)
        {
            StatusCode status = await WriteAsync(
                DoubleNode,
                Variant.FromStructure(new DoubleComplexNumberType { Real = real, Imaginary = imaginary }))
                .ConfigureAwait(false);
            Assert.That(status, Is.EqualTo(StatusCodes.Good));
        }

        private async Task AssertFloatAsync(float real, float imaginary)
        {
            Variant read = await ReadGoodValueAsync(FloatNode).ConfigureAwait(false);
            Assert.That(read.TryGetStructure<ComplexNumberType>(out ComplexNumberType? value), Is.True,
                "The value must be a ComplexNumberType.");
            Assert.That(value!.Real, Is.EqualTo(real));
            Assert.That(value.Imaginary, Is.EqualTo(imaginary));
        }

        private async Task AssertDoubleAsync(double real, double imaginary)
        {
            Variant read = await ReadGoodValueAsync(DoubleNode).ConfigureAwait(false);
            Assert.That(read.TryGetStructure<DoubleComplexNumberType>(out DoubleComplexNumberType? value), Is.True,
                "The value must be a DoubleComplexNumberType.");
            Assert.That(value!.Real, Is.EqualTo(real));
            Assert.That(value.Imaginary, Is.EqualTo(imaginary));
        }

        private async Task<Variant> WriteAndPublishAsync(NodeId nodeId, Variant value)
        {
            uint subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
            try
            {
                IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                    subscriptionId, [nodeId]).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(created[0].StatusCode), Is.True);
                List<MonitoredItemNotification> initial = await PublishUntilAsync(
                    subscriptionId, c => c.Count > 0).ConfigureAwait(false);
                Assert.That(initial, Is.Not.Empty, "The initial value must be reported.");

                Assert.That(await WriteAsync(nodeId, value).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));

                List<MonitoredItemNotification> changes = await PublishUntilAsync(
                    subscriptionId, c => c.Count > 0).ConfigureAwait(false);
                Assert.That(changes, Is.Not.Empty, "The written value must be reported.");
                Assert.That(StatusCode.IsGood(changes[^1].Value.StatusCode), Is.True);
                return changes[^1].Value.WrappedValue;
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
            }
        }
    }
}
