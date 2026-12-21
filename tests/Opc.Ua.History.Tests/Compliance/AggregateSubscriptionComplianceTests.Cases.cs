// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests.Compliance
{
    // One test per aggregate, so that every test case carries its own literal Compliance tag.
    public partial class AggregateSubscriptionComplianceTests
    {
        /// <summary>
        /// The 37 standard aggregates of the server test suite, in website order.
        /// </summary>
        internal static readonly IReadOnlyList<string> AggregateNames =
        [
            "AnnotationCount",
            "Average",
            "Count",
            "Delta",
            "DeltaBounds",
            "DurationBad",
            "DurationGood",
            "DurationInStateNonZero",
            "DurationInStateZero",
            "End",
            "EndBound",
            "Interpolative",
            "Maximum",
            "Maximum2",
            "MaximumActualTime",
            "MaximumActualTime2",
            "Minimum",
            "Minimum2",
            "MinimumActualTime",
            "MinimumActualTime2",
            "NumberOfTransitions",
            "PercentBad",
            "PercentGood",
            "Range",
            "Range2",
            "StandardDeviationPopulation",
            "StandardDeviationSample",
            "Start",
            "StartBound",
            "TimeAverage",
            "TimeAverage2",
            "Total",
            "Total2",
            "VariancePopulation",
            "VarianceSample",
            "WorstQuality",
            "WorstQuality2"
        ];

        [Test]
        [Property("Compliance", "Aggregate Subscription – AnnotationCount | 000")]
        [Property("Compliance", "Aggregate – AnnotationCount | 000")]
        public Task AnnotationCountIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("AnnotationCount");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – AnnotationCount | 001")]
        public Task AnnotationCountAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("AnnotationCount");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Average | 000")]
        [Property("Compliance", "Aggregate – Average | 000")]
        public Task AverageIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Average");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Average | 001")]
        public Task AverageAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Average");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Count | 000")]
        [Property("Compliance", "Aggregate – Count | 000")]
        public Task CountIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Count");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Count | 001")]
        public Task CountAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Count");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Delta | 000")]
        [Property("Compliance", "Aggregate – Delta | 000")]
        public Task DeltaIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Delta");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Delta | 001")]
        public Task DeltaAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Delta");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DeltaBounds | 000")]
        [Property("Compliance", "Aggregate – DeltaBounds | 000")]
        public Task DeltaBoundsIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("DeltaBounds");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DeltaBounds | 001")]
        public Task DeltaBoundsAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("DeltaBounds");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationBad | 000")]
        [Property("Compliance", "Aggregate – DurationBad | 000")]
        public Task DurationBadIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("DurationBad");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationBad | 001")]
        public Task DurationBadAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("DurationBad");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationGood | 000")]
        [Property("Compliance", "Aggregate – DurationGood | 000")]
        public Task DurationGoodIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("DurationGood");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationGood | 001")]
        public Task DurationGoodAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("DurationGood");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationInStateNonZero | 000")]
        [Property("Compliance", "Aggregate – DurationInStateNonZero | 000")]
        public Task DurationInStateNonZeroIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("DurationInStateNonZero");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationInStateNonZero | 001")]
        public Task DurationInStateNonZeroAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("DurationInStateNonZero");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationInStateZero | 000")]
        [Property("Compliance", "Aggregate – DurationInStateZero | 000")]
        public Task DurationInStateZeroIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("DurationInStateZero");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – DurationInStateZero | 001")]
        public Task DurationInStateZeroAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("DurationInStateZero");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – End | 000")]
        [Property("Compliance", "Aggregate – End | 000")]
        public Task EndIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("End");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – End | 001")]
        public Task EndAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("End");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – EndBound | 000")]
        [Property("Compliance", "Aggregate – EndBound | 000")]
        public Task EndBoundIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("EndBound");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – EndBound | 001")]
        public Task EndBoundAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("EndBound");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Interpolative | 000")]
        [Property("Compliance", "Aggregate – Interpolative | 000")]
        public Task InterpolativeIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Interpolative");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Interpolative | 001")]
        public Task InterpolativeAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Interpolative");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Maximum | 000")]
        [Property("Compliance", "Aggregate – Maximum | 000")]
        public Task MaximumIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Maximum");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Maximum | 001")]
        public Task MaximumAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Maximum");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Maximum2 | 000")]
        [Property("Compliance", "Aggregate – Maximum2 | 000")]
        public Task Maximum2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Maximum2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Maximum2 | 001")]
        public Task Maximum2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Maximum2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MaximumActualTime | 000")]
        [Property("Compliance", "Aggregate – MaximumActualTime | 000")]
        public Task MaximumActualTimeIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("MaximumActualTime");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MaximumActualTime | 001")]
        public Task MaximumActualTimeAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("MaximumActualTime");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MaximumActualTime2 | 000")]
        [Property("Compliance", "Aggregate – MaximumActualTime2 | 000")]
        public Task MaximumActualTime2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("MaximumActualTime2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MaximumActualTime2 | 001")]
        public Task MaximumActualTime2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("MaximumActualTime2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Minimum | 000")]
        [Property("Compliance", "Aggregate – Minimum | 000")]
        public Task MinimumIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Minimum");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Minimum | 001")]
        public Task MinimumAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Minimum");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Minimum2 | 000")]
        [Property("Compliance", "Aggregate – Minimum2 | 000")]
        public Task Minimum2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Minimum2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Minimum2 | 001")]
        public Task Minimum2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Minimum2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MinimumActualTime | 000")]
        [Property("Compliance", "Aggregate – MinimumActualTime | 000")]
        public Task MinimumActualTimeIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("MinimumActualTime");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MinimumActualTime | 001")]
        public Task MinimumActualTimeAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("MinimumActualTime");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MinimumActualTime2 | 000")]
        [Property("Compliance", "Aggregate – MinimumActualTime2 | 000")]
        public Task MinimumActualTime2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("MinimumActualTime2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – MinimumActualTime2 | 001")]
        public Task MinimumActualTime2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("MinimumActualTime2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – NumberOfTransitions | 000")]
        [Property("Compliance", "Aggregate – NumberOfTransitions | 000")]
        public Task NumberOfTransitionsIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("NumberOfTransitions");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – NumberOfTransitions | 001")]
        public Task NumberOfTransitionsAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("NumberOfTransitions");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – PercentBad | 000")]
        [Property("Compliance", "Aggregate – PercentBad | 000")]
        public Task PercentBadIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("PercentBad");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – PercentBad | 001")]
        public Task PercentBadAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("PercentBad");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – PercentGood | 000")]
        [Property("Compliance", "Aggregate – PercentGood | 000")]
        public Task PercentGoodIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("PercentGood");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – PercentGood | 001")]
        public Task PercentGoodAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("PercentGood");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Range | 000")]
        [Property("Compliance", "Aggregate – Range | 000")]
        public Task RangeIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Range");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Range | 001")]
        public Task RangeAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Range");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Range2 | 000")]
        [Property("Compliance", "Aggregate – Range2 | 000")]
        public Task Range2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Range2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Range2 | 001")]
        public Task Range2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Range2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – StandardDeviationPopulation | 000")]
        [Property("Compliance", "Aggregate – StandardDeviationPopulation | 000")]
        public Task StandardDeviationPopulationIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("StandardDeviationPopulation");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – StandardDeviationPopulation | 001")]
        public Task StandardDeviationPopulationAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("StandardDeviationPopulation");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – StandardDeviationSample | 000")]
        [Property("Compliance", "Aggregate – StandardDeviationSample | 000")]
        public Task StandardDeviationSampleIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("StandardDeviationSample");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – StandardDeviationSample | 001")]
        public Task StandardDeviationSampleAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("StandardDeviationSample");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Start | 000")]
        [Property("Compliance", "Aggregate – Start | 000")]
        public Task StartIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Start");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Start | 001")]
        public Task StartAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Start");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – StartBound | 000")]
        [Property("Compliance", "Aggregate – StartBound | 000")]
        public Task StartBoundIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("StartBound");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – StartBound | 001")]
        public Task StartBoundAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("StartBound");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – TimeAverage | 000")]
        [Property("Compliance", "Aggregate – TimeAverage | 000")]
        public Task TimeAverageIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("TimeAverage");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – TimeAverage | 001")]
        public Task TimeAverageAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("TimeAverage");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – TimeAverage2 | 000")]
        [Property("Compliance", "Aggregate – TimeAverage2 | 000")]
        public Task TimeAverage2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("TimeAverage2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – TimeAverage2 | 001")]
        public Task TimeAverage2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("TimeAverage2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Total | 000")]
        [Property("Compliance", "Aggregate – Total | 000")]
        public Task TotalIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Total");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Total | 001")]
        public Task TotalAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Total");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Total2 | 000")]
        [Property("Compliance", "Aggregate – Total2 | 000")]
        public Task Total2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("Total2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – Total2 | 001")]
        public Task Total2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("Total2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – VariancePopulation | 000")]
        [Property("Compliance", "Aggregate – VariancePopulation | 000")]
        public Task VariancePopulationIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("VariancePopulation");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – VariancePopulation | 001")]
        public Task VariancePopulationAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("VariancePopulation");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – VarianceSample | 000")]
        [Property("Compliance", "Aggregate – VarianceSample | 000")]
        public Task VarianceSampleIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("VarianceSample");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – VarianceSample | 001")]
        public Task VarianceSampleAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("VarianceSample");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – WorstQuality | 000")]
        [Property("Compliance", "Aggregate – WorstQuality | 000")]
        public Task WorstQualityIsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("WorstQuality");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – WorstQuality | 001")]
        public Task WorstQualityAggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("WorstQuality");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – WorstQuality2 | 000")]
        [Property("Compliance", "Aggregate – WorstQuality2 | 000")]
        public Task WorstQuality2IsListedInAggregateFunctionsAsync()
        {
            return AssertAggregateListedAsync("WorstQuality2");
        }

        [Test]
        [Property("Compliance", "Aggregate Subscription – WorstQuality2 | 001")]
        public Task WorstQuality2AggregateSubscriptionMatchesRawValuesAsync()
        {
            return AssertAggregateSubscriptionAsync("WorstQuality2");
        }
    }
}
