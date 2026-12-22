// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests.Compliance
{
    /// <summary>
    /// Server test suite 3335, "Aggregate – Range2" test case 009: ReadProcessed with an
    /// AggregateConfiguration of PercentDataGood 90 and PercentDataBad 10.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Aggregates")]
    public class AggregatePercentDataComplianceTests : HistoryComplianceFixture
    {
        private const double kInterval = 70_000;
        private const int kIntervalCount = 10;

        /// <summary>
        /// Part 13 §5.4.3.19 Table 67: Range2 is Bad_NoData if Minimum2 or Maximum2 is Bad,
        /// Uncertain_DataSubNormal if one is Uncertain and Good otherwise. Each interval holds seven
        /// samples of the fixed-date segment. From sample 280 on every interval holds or ends
        /// at a Bad or Uncertain sample, so at least 1/7 (14 %) of it is Bad with TreatUncertainAsBad.
        /// </summary>
        [TestCase(280, (byte)90, (byte)10, 0x80000000u, 0x809B0000u, TestName = "Range2IsBadNoDataWhenBoundsAreBad")]
        [TestCase(280, (byte)90, (byte)90, 0x40A40000u, 0x40A40000u, TestName = "Range2IsUncertainWhenBoundsAreUncertain")]
        [TestCase(160, (byte)90, (byte)10, 0x00000000u, 0x00000000u, TestName = "Range2IsGoodWhenBoundsAreGood")]
        [Property("Compliance", "Aggregate – Range2 | 009")]
        public async Task Range2StatusFollowsMinimum2AndMaximum2Async(
            int firstSample,
            byte percentDataGood,
            byte percentDataBad,
            uint expectedMinMax,
            uint expectedRange)
        {
            NodeId[] aggregates =
            [
                ObjectIds.AggregateFunction_Minimum2,
                ObjectIds.AggregateFunction_Maximum2,
                ObjectIds.AggregateFunction_Range2
            ];
            DateTime start = Sample(firstSample);
            NodeId node = Node("Double");
            HistoryReadResponse response = await ReadAsync(
                new ReadProcessedDetails
                {
                    StartTime = start,
                    EndTime = start.AddMilliseconds(kInterval * kIntervalCount),
                    ProcessingInterval = kInterval,
                    AggregateType = aggregates.ToArrayOf(),
                    AggregateConfiguration = new AggregateConfiguration
                    {
                        UseServerCapabilitiesDefaults = false,
                        TreatUncertainAsBad = true,
                        PercentDataGood = percentDataGood,
                        PercentDataBad = percentDataBad,
                        UseSlopedExtrapolation = false
                    }
                },
                TimestampsToReturn.Source,
                [.. aggregates.Select(_ => new HistoryReadValueId { NodeId = node })]).ConfigureAwait(false);

            List<DataValue> minimum = Values(response.Results[0]);
            List<DataValue> maximum = Values(response.Results[1]);
            List<DataValue> range = Values(response.Results[2]);
            Assert.That(minimum, Has.Count.EqualTo(kIntervalCount), "Minimum2");
            Assert.That(maximum, Has.Count.EqualTo(kIntervalCount), "Maximum2");
            Assert.That(range, Has.Count.EqualTo(kIntervalCount), "Range2");

            Assert.Multiple(() =>
            {
                for (int ii = 0; ii < kIntervalCount; ii++)
                {
                    Assert.That(CodeBits(minimum[ii].StatusCode), Is.EqualTo(expectedMinMax), $"Minimum2 [{ii}]");
                    Assert.That(CodeBits(maximum[ii].StatusCode), Is.EqualTo(expectedMinMax), $"Maximum2 [{ii}]");
                    Assert.That(CodeBits(range[ii].StatusCode), Is.EqualTo(expectedRange), $"Range2 [{ii}]");
                    Assert.That(
                        range[ii].StatusCode.AggregateBits & AggregateBits.Calculated,
                        Is.EqualTo(AggregateBits.Calculated),
                        $"Range2 [{ii}] Calculated");
                    if (StatusCode.IsBad(range[ii].StatusCode))
                    {
                        Assert.That(range[ii].WrappedValue.IsNull, Is.True, $"Range2 [{ii}] value");
                    }
                    else
                    {
                        Assert.That(
                            ToDouble(range[ii]),
                            Is.EqualTo(ToDouble(maximum[ii]) - ToDouble(minimum[ii])).Within(1e-9),
                            $"Range2 [{ii}] value");
                    }
                }
            });
        }
    }
}
