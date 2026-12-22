// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using static Opc.Ua.InformationModel.Tests.DataAccessArrayItemTestHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) of the Data Access ArrayItemType conformance unit
    /// for the multi-dimensional subtypes ImageItemType, CubeItemType and
    /// NDimensionArrayItemType, and the Data Access Semantic Changes cases for
    /// ArrayItemType subtypes.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DataAccessArrayItemType")]
    public class DataAccessArrayItemMultiDimComplianceTests : DataAccessArrayItemComplianceBase
    {
        private const uint kCubeHandle = 815;

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 025")]
        public Task ImageBrowseForwardReferencesAsync()
        {
            return BrowseItemStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 026")]
        public Task ImageTranslatePropertyPathsAsync()
        {
            return TranslatePropertiesStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 027")]
        public Task ImageReadIndexRangeAsync()
        {
            return ReadIndexRangeStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 028")]
        public Task ImageReadValueAndValueRankAsync()
        {
            return ReadValueStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 029")]
        public Task ImageReadPropertiesAsync()
        {
            return ReadPropertiesStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 030")]
        public Task ImageWriteAllElementsAsync()
        {
            return WriteAllElementsStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 031")]
        public Task ImageWriteOneElementInsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(Image, insideEuRange: true);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 032")]
        public Task ImageWriteOneElementOutsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(Image, insideEuRange: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 033")]
        public Task ImageSubscribeWriteXAxisElementsAsync()
        {
            return SubscribeWriteStepAsync(Image, ArrayWrite.XAxisElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 034")]
        public Task ImageSubscribeWriteYAxisElementsAsync()
        {
            return SubscribeWriteStepAsync(Image, ArrayWrite.YAxisElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 035")]
        public Task ImageSubscribeWriteXAndYAxisElementsAsync()
        {
            return SubscribeWriteStepAsync(Image, ArrayWrite.XAndYAxisElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 036")]
        public Task ImageSubscribeWriteAllElementsAsync()
        {
            return SubscribeWriteStepAsync(Image, ArrayWrite.AllElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 037")]
        public Task ImageSubscribeWriteFirstElementAsync()
        {
            return SubscribeWriteStepAsync(Image, ArrayWrite.FirstElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 038")]
        public Task ImageSubscribeWriteLastElementAsync()
        {
            return SubscribeWriteStepAsync(Image, ArrayWrite.LastElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 039")]
        public Task ImageSubscribeWriteMiddleTwoElementsAsync()
        {
            return SubscribeWriteStepAsync(Image, ArrayWrite.MiddleTwoElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 040")]
        public Task CubeBrowseForwardReferencesAsync()
        {
            return BrowseItemStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 041")]
        public Task CubeTranslatePropertyPathsAsync()
        {
            return TranslatePropertiesStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 042")]
        public Task CubeReadIndexRangeAsync()
        {
            return ReadIndexRangeStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 043")]
        public Task CubeReadValueAndValueRankAsync()
        {
            return ReadValueStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 044")]
        public Task CubeReadPropertiesAsync()
        {
            return ReadPropertiesStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 045")]
        public Task CubeWriteAllElementsAsync()
        {
            return WriteAllElementsStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 046")]
        public Task CubeWriteOneElementInsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(Cube, insideEuRange: true);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 047")]
        public Task CubeWriteOneElementOutsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(Cube, insideEuRange: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 048")]
        public Task CubeSubscribeWriteAllElementsAsync()
        {
            return SubscribeWriteStepAsync(Cube, ArrayWrite.AllElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 049")]
        public Task CubeSubscribeWriteFirstElementAsync()
        {
            return SubscribeWriteStepAsync(Cube, ArrayWrite.FirstElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 050")]
        public Task CubeSubscribeWriteLastElementAsync()
        {
            return SubscribeWriteStepAsync(Cube, ArrayWrite.LastElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 051")]
        public Task CubeSubscribeWriteMiddleTwoElementsAsync()
        {
            return SubscribeWriteStepAsync(Cube, ArrayWrite.MiddleTwoElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 052")]
        public Task CubeWriteAllElementsOfAllDimensionsAndPublishAsync()
        {
            return SubscribeWriteStepAsync(Cube, ArrayWrite.AllElements);
        }

        /// <summary>
        /// "2" names only the first dimension of the cube. Part 4 7.27 requires all
        /// dimensions in a NumericRange, so the write is rejected with
        /// Bad_IndexRangeNoData and no data change is reported.
        /// </summary>
        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 053")]
        public Task CubeWriteIndexRangeFirstDimensionElementAsync()
        {
            return CubePartialIndexRangeWriteStepAsync("2", [1, 4, 4], expectGood: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 054")]
        public Task CubeWriteIndexRangeFirstDimensionRangeAsync()
        {
            return CubePartialIndexRangeWriteStepAsync("2:3", [2, 4, 4], expectGood: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 055")]
        public Task CubeWriteIndexRangeSecondDimensionAsync()
        {
            return CubePartialIndexRangeWriteStepAsync("2,2", [1, 1, 4], expectGood: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 056")]
        public Task CubeWriteIndexRangeThirdDimensionAsync()
        {
            return CubePartialIndexRangeWriteStepAsync("2,2,2", [1, 1, 1], expectGood: true);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 057")]
        public Task CubeSubscribePropertyChangeAsync()
        {
            return SemanticChangeStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 058")]
        public Task NDimensionBrowseForwardReferencesAsync()
        {
            return BrowseItemStepAsync(NDimension);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 059")]
        public Task NDimensionTranslatePropertyPathsAsync()
        {
            return TranslatePropertiesStepAsync(NDimension);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 060")]
        public Task NDimensionReadIndexRangeAsync()
        {
            return ReadIndexRangeStepAsync(NDimension);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 061")]
        public async Task NDimensionReadValueAndAxisDefinitionAsync()
        {
            NodeId nodeId = Item(NDimension);
            NodeId axisDefinitionId = await GetPropertyIdAsync(
                Session, nodeId, BrowseNames.AxisDefinition).ConfigureAwait(false);
            List<DataValue> results = await ReadManyAsync(Session,
            [
                new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value },
                new ReadValueId { NodeId = axisDefinitionId, AttributeId = Attributes.Value }
            ]).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            NumericArray value = ToNumericArray(results[0].WrappedValue);

            // one AxisInformation per dimension of the value
            AssertPropertyValue(BrowseNames.AxisDefinition, results[1].WrappedValue, value.Rank);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 062")]
        public Task NDimensionWriteAllElementsAsync()
        {
            return WriteAllElementsStepAsync(NDimension);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 063")]
        public Task NDimensionWriteOneElementInsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(NDimension, insideEuRange: true);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 064")]
        public Task NDimensionWriteOneElementOutsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(NDimension, insideEuRange: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 065")]
        public Task NDimensionWriteAllElementsAndPublishAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.AllElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 066")]
        public Task NDimensionWriteFirstElementOfFirstDimensionAndPublishAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.FirstElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 067")]
        public Task NDimensionWriteLastElementOfLastDimensionAndPublishAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.LastElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 068")]
        public Task NDimensionWriteMiddleTwoElementsOfAllDimensionsAndPublishAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.MiddleTwoElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 069")]
        public Task NDimensionSubscribePropertyChangeAsync()
        {
            return SemanticChangeStepAsync(NDimension);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 070")]
        public Task NDimensionSubscribeWriteAllElementsAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.AllElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 071")]
        public Task NDimensionSubscribeWriteFirstElementAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.FirstElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 072")]
        public Task NDimensionSubscribeWriteLastElementAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.LastElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 073")]
        public Task NDimensionSubscribeWriteMiddleTwoElementsAsync()
        {
            return SubscribeWriteStepAsync(NDimension, ArrayWrite.MiddleTwoElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-007")]
        public Task ImageReadIndexRangeOutOfBoundsAsync()
        {
            return ReadOutOfBoundsStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-008")]
        public Task ImageWriteIndexRangeOutOfBoundsAsync()
        {
            return WriteOutOfBoundsStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-010")]
        public Task CubeReadIndexRangeOutOfBoundsAsync()
        {
            return ReadOutOfBoundsStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-011")]
        public Task CubeWriteIndexRangeOutOfBoundsAsync()
        {
            return WriteOutOfBoundsStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-012")]
        public Task CubeWriteAllPropertiesAsync()
        {
            return WriteAllPropertiesStepAsync(Cube);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-014")]
        public Task NDimensionReadIndexRangeOutOfBoundsAsync()
        {
            return ReadOutOfBoundsStepAsync(NDimension);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-015")]
        public Task NDimensionWriteIndexRangeOutOfBoundsAsync()
        {
            return WriteOutOfBoundsStepAsync(NDimension);
        }

        [Test]
        [Property("Compliance", "Data Access Semantic Changes | Err-001")]
        public async Task AllArrayItemSubtypesSemanticsChangedOnPropertyWriteAsync()
        {
            foreach (string item in new[] { YArray, XYArray, Image, Cube, NDimension })
            {
                await SemanticChangeStepAsync(item).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access Semantic Changes | Err-002")]
        public Task CubeSemanticsChangedOnPropertyWriteAsync()
        {
            return SemanticChangeStepAsync(Cube);
        }

        /// <summary>
        /// Grows the cube to 4x4x4 (its ArrayDimensions are 0,0,0, so the size may
        /// change), monitors it and writes with the given IndexRange. A NumericRange
        /// that names all three dimensions writes the element and reports a data
        /// change; one that names fewer dimensions is invalid (Part 4 7.27) and
        /// fails with Bad_IndexRangeNoData without a data change.
        /// </summary>
        private async Task CubePartialIndexRangeWriteStepAsync(
            string indexRange,
            int[] shape,
            bool expectGood)
        {
            NodeId nodeId = Item(Cube);
            NumericArray original = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
            var big = new NumericArray(
                [.. Enumerable.Range(0, 64).Select(i => (double)i)],
                [4, 4, 4]);
            uint subscriptionId = 0;
            try
            {
                Assert.That(
                    await WriteAsync(Session, nodeId, big.ToVariant()).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good),
                    "Writing a 4x4x4 cube failed.");

                subscriptionId = await CreateSubscriptionAsync(Session).ConfigureAwait(false);
                await MonitorValueAsync(Session, subscriptionId, nodeId, kCubeHandle).ConfigureAwait(false);
                DataValue? initial = await WaitForDataChangeAsync(
                    Session, subscriptionId, kCubeHandle, _ => true).ConfigureAwait(false);
                Assert.That(initial, Is.Not.Null, "No initial data change received.");

                int count = shape.Aggregate(1, (a, b) => a * b);
                double[] values = [.. Enumerable.Repeat(50.0, count)];
                StatusCode result = await WriteAsync(
                    Session,
                    nodeId,
                    Variant.From(values.ToMatrixOf(shape)),
                    indexRange).ConfigureAwait(false);

                NumericArray expected = big.Clone();
                if (expectGood)
                {
                    Assert.That(result, Is.EqualTo(StatusCodes.Good), $"IndexRange {indexRange}");
                    expected.Values[expected.FlatIndexOf(2, 2, 2)] = 50.0;
                    DataValue? change = await WaitForDataChangeAsync(
                        Session,
                        subscriptionId,
                        kCubeHandle,
                        dv => ToNumericArray(dv.WrappedValue).Values.SequenceEqual(expected.Values))
                        .ConfigureAwait(false);
                    Assert.That(change, Is.Not.Null, "No data change with the written element received.");
                }
                else
                {
                    Assert.That(result, Is.EqualTo(StatusCodes.BadIndexRangeNoData), $"IndexRange {indexRange}");
                    List<DataValue> changes = await CollectDataChangesAsync(
                        Session, subscriptionId, kCubeHandle, 1000).ConfigureAwait(false);
                    Assert.That(changes, Is.Empty, "Data change after a rejected write.");
                }

                NumericArray readBack = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
                Assert.That(readBack.Values, Is.EqualTo(expected.Values));
            }
            finally
            {
                if (subscriptionId != 0)
                {
                    await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
                }
                await WriteAsync(Session, nodeId, original.ToVariant()).ConfigureAwait(false);
            }
        }
    }
}
