// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Calculates the value of an aggregate.
    /// </summary>
    public class AggregateCalculator : IAggregateCalculator
    {
        /// <summary>
        /// Initializes the calculation stream.
        /// </summary>
        /// <param name="aggregateId">The aggregate function to apply.</param>
        /// <param name="startTime">The start time.</param>
        /// <param name="endTime">The end time.</param>
        /// <param name="processingInterval">The processing interval.</param>
        /// <param name="stepped">Whether to use stepped interpolation.</param>
        /// <param name="configuration">The aggregate configuration.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        public AggregateCalculator(
            NodeId aggregateId,
            DateTimeUtc startTime,
            DateTimeUtc endTime,
            double processingInterval,
            bool stepped,
            AggregateConfiguration configuration,
            ITelemetryContext telemetry)
        {
            m_logger = telemetry.CreateLogger<AggregateCalculator>();
            AggregateId = aggregateId;
            StartTime = startTime;
            EndTime = endTime;
            ProcessingInterval = processingInterval;
            m_stepped = stepped;
            Configuration = configuration;
            TimeFlowsBackward = endTime < startTime;

            // slices advance by the processing interval, so a NaN, infinite, negative or
            // sub-tick interval would never move past the start time.
            if (double.IsNaN(processingInterval) ||
                double.IsInfinity(processingInterval) ||
                processingInterval < 0 ||
                (processingInterval > 0 && processingInterval * TimeSpan.TicksPerMillisecond < 1))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(processingInterval),
                    processingInterval,
                    "The processingInterval must be zero or a finite, positive number of at least one tick.");
            }

            if (processingInterval == 0)
            {
                if (endTime == DateTimeUtc.MinValue || startTime == DateTimeUtc.MinValue)
                {
                    throw new ArgumentException(
                        "Non-zero processingInterval required.",
                        nameof(processingInterval));
                }

                ProcessingInterval = Math.Abs((endTime - startTime).TotalMilliseconds);
            }

            m_values = new LinkedList<DataValue>();
        }

        /// <summary>
        /// The aggregate function applied by the calculator.
        /// </summary>
        public NodeId AggregateId { get; }

        /// <summary>
        /// Calculates the value at a requested timestamp using the Part 13
        /// simple or interpolated bounding-value rules.
        /// </summary>
        /// <param name="orderedValues">
        /// Raw values ordered by ascending source timestamp.
        /// </param>
        /// <param name="requestedTime">The timestamp to calculate.</param>
        /// <param name="useSimpleBounds">
        /// Whether nearest raw values, rather than nearest non-Bad values,
        /// define the interpolation bounds.
        /// </param>
        /// <param name="stepped">
        /// Whether the historized signal uses stepped interpolation.
        /// </param>
        /// <returns>The exact or calculated value.</returns>
        public static DataValue CalculateAtTime(
            ArrayOf<DataValue> orderedValues,
            DateTimeUtc requestedTime,
            bool useSimpleBounds,
            bool stepped)
        {
            if (orderedValues.IsNull || orderedValues.Count == 0)
            {
                return CreateAtTimeNoDataValue(requestedTime);
            }


            int afterIndex = FindFirstValueAtOrAfter(
                orderedValues,
                requestedTime);
            if (afterIndex < orderedValues.Count &&
                orderedValues[afterIndex].SourceTimestamp == requestedTime)
            {
                DataValue exact = orderedValues[afterIndex].Copy();
                return exact.WithStatus(
                    exact.StatusCode.WithAggregateBits(AggregateBits.Raw));
            }

            int beforeIndex = afterIndex - 1;
            if (useSimpleBounds)
            {
                if (beforeIndex < 0 ||
                    StatusCode.IsBad(orderedValues[beforeIndex].StatusCode))
                {
                    return CreateAtTimeNoDataValue(requestedTime);
                }

                DataValue before = orderedValues[beforeIndex];
                if (stepped)
                {
                    DataValue steppedValue = SteppedInterpolate(
                        requestedTime,
                        before);
                    return afterIndex < orderedValues.Count
                        ? steppedValue
                        : MarkAtTimeUncertain(steppedValue);
                }
                if (afterIndex >= orderedValues.Count ||
                    StatusCode.IsBad(orderedValues[afterIndex].StatusCode))
                {
                    return MarkAtTimeUncertain(
                        SteppedInterpolate(requestedTime, before));
                }
                return SlopedInterpolate(
                    requestedTime,
                    before,
                    orderedValues[afterIndex]);
            }

            bool skippedBad = false;
            while (beforeIndex >= 0 &&
                StatusCode.IsBad(orderedValues[beforeIndex].StatusCode))
            {
                skippedBad = true;
                beforeIndex--;
            }
            if (beforeIndex < 0)
            {
                return CreateAtTimeNoDataValue(requestedTime);
            }

            DataValue nonBadBefore = orderedValues[beforeIndex];
            if (stepped)
            {
                DataValue steppedValue = SteppedInterpolate(
                    requestedTime,
                    nonBadBefore);
                return skippedBad || afterIndex >= orderedValues.Count
                    ? MarkAtTimeUncertain(steppedValue)
                    : steppedValue;
            }

            while (afterIndex < orderedValues.Count &&
                StatusCode.IsBad(orderedValues[afterIndex].StatusCode))
            {
                skippedBad = true;
                afterIndex++;
            }
            DataValue calculated;
            if (afterIndex < orderedValues.Count)
            {
                calculated = SlopedInterpolate(
                    requestedTime,
                    nonBadBefore,
                    orderedValues[afterIndex]);
            }
            else
            {
                int secondBeforeIndex = beforeIndex - 1;
                while (secondBeforeIndex >= 0 &&
                    (StatusCode.IsBad(
                        orderedValues[secondBeforeIndex].StatusCode) ||
                        orderedValues[secondBeforeIndex].SourceTimestamp ==
                            nonBadBefore.SourceTimestamp))
                {
                    secondBeforeIndex--;
                }
                calculated = secondBeforeIndex >= 0
                    ? SlopedInterpolate(
                        requestedTime,
                        orderedValues[secondBeforeIndex],
                        nonBadBefore)
                    : SteppedInterpolate(requestedTime, nonBadBefore);
                skippedBad = true;
            }
            return skippedBad
                ? MarkAtTimeUncertain(calculated)
                : calculated;
        }

        /// <summary>
        /// Queues a raw value for processing.
        /// </summary>
        /// <param name="value">The data value to process.</param>
        /// <returns>True if successful, false if the timestamp has been superseded by values already in the stream.</returns>
        public bool QueueRawValue(DataValue value)
        {
            // ignore bad data.
            if (value.IsNull)
            {
                return false;
            }

            // ignore placeholders in the stream.
            if (value.StatusCode == StatusCodes.BadNoData ||
                value.StatusCode == StatusCodes.BadBoundNotFound)
            {
                return true;
            }

            // ensure values are being queued in the right order.
            if (TimeFlowsBackward)
            {
                if (m_values.First != null && CompareTimestamps(value, m_values.First) > 0)
                {
                    return false;
                }
            }
            else if (m_values.Last != null && CompareTimestamps(value, m_values.Last) < 0)
            {
                return false;
            }

            // track the chronological start and end of the queued data. Values arrive
            // newest-first when time flows backward, so the queue order cannot be used for
            // either; rejected out-of-order values must not move the data edges.
            if (m_startOfData == DateTimeUtc.MinValue || value.SourceTimestamp < m_startOfData)
            {
                m_startOfData = value.SourceTimestamp;
            }

            if (value.SourceTimestamp > m_endOfData)
            {
                m_endOfData = value.SourceTimestamp;
            }

            // non-numeric values cannot be interpolated with a sloped line.
            if (!m_nonNumericData &&
                !value.WrappedValue.IsNull &&
                !TypeInfo.IsNumericType(value.WrappedValue.TypeInfo.BuiltInType))
            {
                m_nonNumericData = true;
            }

            // ensure value list is always ordered from past to future.
            if (TimeFlowsBackward)
            {
                m_values.AddFirst(value);
            }
            else if (MaxRawValues > 0 &&
                m_values.Count >= MaxRawValues &&
                CountValuesFromSliceStart() >= MaxRawValues &&
                CanReplaceNewestValue(value))
            {
                // keep the number of values held bounded: the newest held value is replaced,
                // so an interval keeps its earliest values and its latest value. The node
                // stays in place, so the references of the current slice remain valid.
                LinkedListNode<DataValue> last = m_values.Last!;
                RecordDiscardedValue(GetTimestamp(last.Value));
                last.Value = value;
            }
            else
            {
                m_values.AddLast(value);
            }

            return true;
        }

        /// <summary>
        /// The maximum number of raw values held by the calculator, or zero or less for no
        /// limit. Only applies when time flows forward. When the limit is reached, a new value
        /// replaces the newest held value of the same interval, or the newest value held while
        /// the current interval waits for its late bound, and every interval that lost a value
        /// is reported Uncertain_DataSubNormal instead of Good. Only the values from the start of
        /// the current interval count; the values before it are pruned to its early bounds.
        /// </summary>
        internal int MaxRawValues { get; set; }

        /// <summary>
        /// The number of raw values the calculator currently holds.
        /// </summary>
        internal int RawValueCount => m_values.Count;

        /// <summary>
        /// Returns the number of held values at or after the start of the current slice, so
        /// the early bounds kept for the slice do not count against its raw value limit.
        /// Values that precede the slice (a start time in the future, or stale timestamps
        /// repeated before the first interval completes) are first pruned to the bounds of the
        /// slice, so they cannot grow without limit and the scan stays short.
        /// </summary>
        private int CountValuesFromSliceStart()
        {
            TimeSlice? slice = CurrentSlice;
            if (slice == null)
            {
                return m_values.Count;
            }

            int before = CountValuesBeforeSlice(slice, kMaxValuesBeforeSlice + 1);
            if (before > kMaxValuesBeforeSlice)
            {
                // the values queued since the last update may hold new early bounds. A
                // complete slice has seen all of them, and must keep its late bound.
                if (!slice.Complete)
                {
                    UpdateSlice(slice);
                }
                RemoveValuesBeforeSlice(slice);
                before = CountValuesBeforeSlice(slice, int.MaxValue);
            }

            return m_values.Count - before;
        }

        /// <summary>
        /// Counts the held values before the start of the slice, up to a limit.
        /// </summary>
        private int CountValuesBeforeSlice(TimeSlice slice, int limit)
        {
            int before = 0;
            for (LinkedListNode<DataValue>? ii = m_values.First;
                ii != null && before < limit && CompareTimestamps(slice.StartTime, ii) > 0;
                ii = ii.Next)
            {
                before++;
            }

            return before;
        }

        /// <summary>
        /// The most values that remain before a slice once the values that no interval needs
        /// are removed: the second early bound, the early bound and the latest value before it.
        /// </summary>
        private const int kMaxValuesBeforeSlice = 3;

        /// <summary>
        /// Returns true if the newest held value can be replaced by the new value: both lie in
        /// the current slice, have the same timestamp, or are both after its end while the slice
        /// waits for its late bound and the held one is Bad. The value at the end of the slice is
        /// kept when a later value arrives, and so is a non-Bad value after the end, which
        /// completes the slice.
        /// </summary>
        private bool CanReplaceNewestValue(DataValue value)
        {
            TimeSlice? slice = CurrentSlice;
            LinkedListNode<DataValue>? last = m_values.Last;
            if (slice == null || last == null)
            {
                return false;
            }

            DateTimeUtc valueTime = GetTimestamp(value);
            DateTimeUtc lastTime = GetTimestamp(last.Value);
            if (valueTime < slice.EndTime)
            {
                return lastTime >= slice.StartTime;
            }

            // a value at the end itself belongs to the slice and the slice scan has passed it,
            // so only a value with the same timestamp may take its place.
            if (lastTime == slice.EndTime)
            {
                return valueTime == lastTime;
            }

            return lastTime > slice.EndTime && !IsBoundCandidate(last.Value);
        }

        /// <summary>
        /// Returns the timestamp of a value according to the current UseServerTimestamp setting.
        /// </summary>
        private DateTimeUtc GetTimestamp(DataValue value)
        {
            return UseServerTimestamp ? value.ServerTimestamp : value.SourceTimestamp;
        }

        /// <summary>
        /// Remembers the timestamp of a raw value that was not kept, so the intervals it belongs
        /// to are reported Uncertain_DataSubNormal.
        /// </summary>
        private void RecordDiscardedValue(DateTimeUtc timestamp)
        {
            if (!m_hasDiscardedValues)
            {
                m_hasDiscardedValues = true;
                m_discardedFrom = timestamp;
                m_discardedTo = timestamp;
                return;
            }

            if (timestamp < m_discardedFrom)
            {
                m_discardedFrom = timestamp;
            }

            if (timestamp > m_discardedTo)
            {
                m_discardedTo = timestamp;
            }
        }

        /// <summary>
        /// Removes the values that no later interval needs once a slice moving forward is created:
        /// the values before its second early bound (or early bound), and the Bad values between
        /// its early bound and the latest value before the slice. Without an early bound only the
        /// latest value before the slice is kept. Later intervals only use the bounds, the value
        /// that follows the early bound and the latest value before a time, so the result does
        /// not change.
        /// </summary>
        private void RemoveValuesBeforeSlice(TimeSlice slice)
        {
            // find the latest value before the start of the slice. The scan runs forward from the
            // early bound (a value before the slice; everything before it goes anyway) and stops
            // at the slice, so callers that queue many later values before draining do not pay
            // for them on every slice.
            LinkedListNode<DataValue>? latestBefore = null;
            for (LinkedListNode<DataValue>? ii = slice.EarlyBound ?? m_values.First;
                ii != null && CompareTimestamps(slice.StartTime, ii) > 0;
                ii = ii.Next)
            {
                latestBefore = ii;
            }

            if (latestBefore == null)
            {
                return;
            }

            LinkedListNode<DataValue> keepFrom =
                slice.SecondEarlyBound ?? slice.EarlyBound ?? latestBefore;
            for (LinkedListNode<DataValue>? ii = keepFrom.Previous; ii != null;)
            {
                LinkedListNode<DataValue>? previous = ii.Previous;
                m_values.Remove(ii);
                ii = previous;
            }

            // the values between the early bound and the latest value before the slice are Bad.
            if (slice.EarlyBound != null && !ReferenceEquals(slice.EarlyBound, latestBefore))
            {
                for (LinkedListNode<DataValue>? ii = latestBefore.Previous;
                    ii != null && !ReferenceEquals(ii, slice.EarlyBound);)
                {
                    LinkedListNode<DataValue>? previous = ii.Previous;
                    m_values.Remove(ii);
                    ii = previous;
                }
            }

            // so are the values between the second early bound and the early bound; only the
            // two bounds themselves are used.
            if (slice.SecondEarlyBound != null && slice.EarlyBound != null)
            {
                for (LinkedListNode<DataValue>? ii = slice.EarlyBound.Previous;
                    ii != null && !ReferenceEquals(ii, slice.SecondEarlyBound);)
                {
                    LinkedListNode<DataValue>? previous = ii.Previous;
                    m_values.Remove(ii);
                    ii = previous;
                }
            }
        }

        /// <summary>
        /// Tries to produce the next processed value.
        /// </summary>
        /// <param name="returnPartial">If true a partial interval should be processed.</param>
        /// <param name="value">The processed value when this method returns <c>true</c>.</param>
        /// <returns><c>true</c> if a processed value is available; otherwise <c>false</c>.</returns>
        public bool TryGetProcessedValue(bool returnPartial, out DataValue value)
        {
            // check if all done.
            if (Complete)
            {
                value = default;
                return false;
            }

            // update the slice.
            if (CurrentSlice == null)
            {
                CurrentSlice = CreateSlice(null!);
            }
            else
            {
                UpdateSlice(CurrentSlice);
            }

            // check if a value can be produced.
            if (!CurrentSlice.Complete && !returnPartial)
            {
                value = default;
                return false;
            }

            // check if the slice extends beyond the range of available data.
            DateTimeUtc earlyTime = CurrentSlice.StartTime;
            DateTimeUtc lateTime = CurrentSlice.EndTime;

            if (CompareTimestamps(lateTime, m_values.First!) < 0 ||
                CompareTimestamps(earlyTime, m_values.Last!) > 0)
            {
                CurrentSlice.OutOfDataRange = true;
            }

            m_logger.ComputingAggregateStartTimeHHMmSsFff(CurrentSlice.StartTime);

            // compute the value.
            DataValue computed;
            try
            {
                computed = ComputeValue(CurrentSlice);
            }
            catch (OverflowException)
            {
                computed = new DataValue(
                    Variant.Null,
                    StatusCodes.BadTypeMismatch,
                    GetTimestamp(CurrentSlice),
                    GetTimestamp(CurrentSlice));
            }
            catch (InvalidCastException)
            {
                computed = new DataValue(
                    Variant.Null,
                    StatusCodes.BadTypeMismatch,
                    GetTimestamp(CurrentSlice),
                    GetTimestamp(CurrentSlice));
            }

            // check if overlapping the start or end of data (Part 13 §5.3.3.2). Both checks
            // use the chronological interval, so they apply in either time direction.
            if (SetPartialBit)
            {
                if (m_startOfData > earlyTime && m_startOfData < lateTime)
                {
                    computed = computed.WithStatus(computed.StatusCode.WithAggregateBits(
                        computed.StatusCode.AggregateBits | AggregateBits.Partial));
                }

                if (!UsingExtrapolation &&
                    m_endOfData >= earlyTime &&
                    m_endOfData < lateTime)
                {
                    computed = computed.WithStatus(computed.StatusCode.WithAggregateBits(
                        computed.StatusCode.AggregateBits | AggregateBits.Partial));
                }
            }

            // force value to null if status code is bad.
            if (StatusCode.IsBad(computed.StatusCode))
            {
                computed = computed.WithWrappedValue(Variant.Null);
            }

            // the interval was calculated from a subset of its raw values.
            if (m_hasDiscardedValues)
            {
                if (m_discardedFrom <= lateTime &&
                    m_discardedTo >= earlyTime &&
                    StatusCode.IsGood(computed.StatusCode))
                {
                    computed = computed.WithStatus(computed.StatusCode
                        .WithCodeBits(StatusCodes.UncertainDataSubNormal));
                }

                if (m_discardedTo < lateTime)
                {
                    m_hasDiscardedValues = false;
                }
            }

            // delete unneeded data.
            if (TimeFlowsBackward)
            {
                if (CurrentSlice.LateBound != null)
                {
                    LinkedListNode<DataValue>? ii = CurrentSlice.LateBound.Next;

                    while (ii != null)
                    {
                        LinkedListNode<DataValue>? next = ii.Next;
                        m_values.Remove(ii);
                        ii = next;
                    }
                }
            }
            else if (CurrentSlice.EarlyBound != null)
            {
                LinkedListNode<DataValue>? ii = CurrentSlice.EarlyBound.Previous;

                if (CurrentSlice.SecondEarlyBound != null)
                {
                    ii = CurrentSlice.SecondEarlyBound.Previous;
                }

                while (ii != null)
                {
                    LinkedListNode<DataValue>? next = ii.Previous;
                    m_values.Remove(ii);
                    ii = next;
                }
            }

            // check if more to be done.
            Complete =
                (!TimeFlowsBackward && CurrentSlice.EndTime >= EndTime) ||
                (TimeFlowsBackward && CurrentSlice.StartTime <= EndTime);

            if (Complete)
            {
                // check if overlapping the end of data.
                if (SetPartialBit &&
                    !UsingExtrapolation &&
                    !TimeFlowsBackward &&
                    m_endOfData >= earlyTime &&
                    m_endOfData < lateTime)
                {
                    computed = computed.WithStatus(computed.StatusCode.WithAggregateBits(
                        computed.StatusCode.AggregateBits | AggregateBits.Partial));
                }
            }
            else
            {
                CurrentSlice = CreateSlice(CurrentSlice);
            }

            // return the processed value.
            value = computed;
            return true;
        }

        /// <summary>
        /// Returns true if the specified time is later than the end of the current interval.
        /// </summary>
        /// <remarks>Return true if time flows forward and the time is later than the end time.</remarks>
        public bool HasEndTimePassed(DateTimeUtc currentTime)
        {
            if (CurrentSlice == null)
            {
                return false;
            }

            if (TimeFlowsBackward)
            {
                return CurrentSlice.EndTime >= currentTime;
            }

            return CurrentSlice.EndTime <= currentTime;
        }

        /// <summary>
        /// The start time for the request.
        /// </summary>
        protected DateTimeUtc StartTime { get; }

        /// <summary>
        /// The end time for the request.
        /// </summary>
        protected DateTimeUtc EndTime { get; }

        /// <summary>
        /// The processing interval for the request.
        /// </summary>
        protected double ProcessingInterval { get; }

        /// <summary>
        /// True if the data series requires stepped interpolation: the variable is
        /// configured as Stepped, or its values are not numeric. Only numeric values
        /// can be interpolated with a sloped line (Part 13 §5.4.2.3, Table 50), so
        /// Boolean, String and other non-numeric values always use the value of the
        /// prior raw value.
        /// </summary>
        protected bool Stepped => m_stepped || m_nonNumericData;

        /// <summary>
        /// True if values calculated by sloped interpolation are converted back to the
        /// data type of the raw values (Part 4 §7.7.3), as aggregates that return the raw
        /// data type need. TimeAverage and Total return a Double and use the real-valued
        /// bound (Part 13 §3.1.8), so their calculator clears it.
        /// </summary>
        protected bool CastBoundsToSourceType { get; set; } = true;

        /// <summary>
        /// The configuration to use when processing.
        /// </summary>
        protected AggregateConfiguration Configuration { get; }

        /// <summary>
        /// Whether to use the server timestamp for all processing.
        /// </summary>
        protected bool UseServerTimestamp { get; }

        /// <summary>
        /// True if data is being processed in reverse order.
        /// </summary>
        protected bool TimeFlowsBackward { get; }

        /// <summary>
        /// Whether to use the server timestamp for all processing.
        /// </summary>
        protected TimeSlice CurrentSlice { get; private set; } = null!;

        /// <summary>
        /// True if all values required for the request have been received and processed
        /// </summary>
        protected bool Complete { get; private set; }

        /// <summary>
        /// True if the GetProcessedValue method should set the Partial bit when appropriate.
        /// </summary>
        protected bool SetPartialBit { get; set; }

        /// <summary>
        /// True if data is extrapolated after the end of data.
        /// </summary>
        protected bool UsingExtrapolation { get; set; }

        /// <summary>
        /// Compares timestamps for two DataValues according to the current UseServerTimestamp setting.
        /// </summary>
        /// <param name="value1">The first value to compare.</param>
        /// <param name="value2">The second value to compare.</param>
        /// <returns>Less than 0 if value1 is earlier than value2; 0 if they are equal; Greater than zero otherwise.</returns>
        protected int CompareTimestamps(DataValue value1, DataValue value2)
        {
            if (value1.IsNull)
            {
                return value2.IsNull ? 0 : -1;
            }

            if (value2.IsNull)
            {
                return +1;
            }

            if (UseServerTimestamp)
            {
                int result = value1.ServerTimestamp.CompareTo(value2.ServerTimestamp);

                if (result == 0)
                {
                    return value1.ServerPicoseconds.CompareTo(value2.ServerPicoseconds);
                }

                return result;
            }
            else
            {
                int result = value1.SourceTimestamp.CompareTo(value2.SourceTimestamp);

                if (result == 0)
                {
                    return value1.SourcePicoseconds.CompareTo(value2.SourcePicoseconds);
                }

                return result;
            }
        }

        /// <summary>
        /// Compares timestamps for two DataValues according to the current UseServerTimestamp setting.
        /// </summary>
        /// <param name="value1">The first value to compare.</param>
        /// <param name="value2">The second value to compare.</param>
        /// <returns>Less than 0 if value1 is earlier than value2; 0 if they are equal; Greater than zero otherwise.</returns>
        protected int CompareTimestamps(DataValue value1, LinkedListNode<DataValue> value2)
        {
            if (value2 == null)
            {
                return value1.IsNull ? 0 : +1;
            }

            return CompareTimestamps(value1, value2.Value);
        }

        /// <summary>
        /// Compares timestamps for two DataValues according to the current UseServerTimestamp setting.
        /// </summary>
        /// <param name="value1">The first value to compare.</param>
        /// <param name="value2">The second value to compare.</param>
        /// <returns>Less than 0 if value1 is earlier than value2; 0 if they are equal; Greater than zero otherwise.</returns>
        protected int CompareTimestamps(
            LinkedListNode<DataValue> value1,
            LinkedListNode<DataValue> value2)
        {
            if (value1 == null)
            {
                return value2 == null ? 0 : -1;
            }

            if (value2 == null)
            {
                return +1;
            }

            return CompareTimestamps(value1.Value, value2.Value);
        }

        /// <summary>
        /// Compares timestamps for a timestamp to a DataValue according to the current UseServerTimestamp setting.
        /// </summary>
        /// <param name="value1">The timestamp to compare.</param>
        /// <param name="value2">The data value to compare.</param>
        /// <returns>Less than 0 if value1 is earlier than value2; 0 if they are equal; Greater than zero otherwise.</returns>
        protected int CompareTimestamps(DateTimeUtc value1, LinkedListNode<DataValue> value2)
        {
            if (value2 == null || value2.Value.IsNull)
            {
                return +1;
            }

            if (UseServerTimestamp)
            {
                return value1.CompareTo(value2.Value.ServerTimestamp);
            }

            return value1.CompareTo(value2.Value.SourceTimestamp);
        }

        /// <summary>
        /// Checks if the value is good according to the configuration rules.
        /// </summary>
        /// <param name="value">The value to test.</param>
        /// <returns>True if the value is good.</returns>
        protected bool IsGood(DataValue value)
        {
            if (value.IsNull)
            {
                return false;
            }

            if (Configuration.TreatUncertainAsBad)
            {
                if (StatusCode.IsNotGood(value.StatusCode))
                {
                    return false;
                }
            }
            else if (StatusCode.IsBad(value.StatusCode))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Checks if the value is Good whatever TreatUncertainAsBad is. Aggregates whose
        /// definition speaks of Good values (Average, Count, Delta, StandardDeviation*,
        /// Variance*) use only Good values: the aggregate definition wins over the general
        /// rule of Part 13 §4.2.1.2 (Mantis 11495 ~0025874, 7975).
        /// </summary>
        /// <param name="value">The value to test.</param>
        /// <returns>True if the value is Good.</returns>
        protected static bool IsGoodValue(DataValue value)
        {
            return !value.IsNull && StatusCode.IsGood(value.StatusCode);
        }

        /// <summary>
        /// Checks if a raw value can form a bounding value. Part 13 §3.1.8 and §3.1.9 build
        /// bounding values from non-Bad raw values; TreatUncertainAsBad does not apply to them
        /// (Mantis 11462), an Uncertain raw value makes the bound Uncertain_DataSubNormal instead.
        /// </summary>
        /// <param name="value">The raw value to test.</param>
        /// <returns>True if the value is not Bad.</returns>
        protected static bool IsBoundCandidate(DataValue value)
        {
            return !value.IsNull && !StatusCode.IsBad(value.StatusCode);
        }

        /// <summary>
        /// Stores information about a slice of data to be processed.
        /// </summary>
        protected class TimeSlice
        {
            /// <summary>
            /// The start time for the slice.
            /// </summary>
            public DateTimeUtc StartTime { get; set; }

            /// <summary>
            /// The end time for the slice.
            /// </summary>
            public DateTimeUtc EndTime { get; set; }

            /// <summary>
            /// True if the slice is a partial interval.
            /// </summary>
            public bool Partial { get; set; }

            /// <summary>
            /// True if all of the data required to process the slice has been collected.
            /// </summary>
            public bool Complete { get; set; }

            /// <summary>
            /// True if the slice includes times that are outside of the available dataset.
            /// </summary>
            public bool OutOfDataRange { get; set; }

            /// <summary>
            /// The first early bound for the slice.
            /// </summary>
            public LinkedListNode<DataValue> EarlyBound { get; set; } = null!;

            /// <summary>
            /// The second early bound for the slice (always earlier than the first).
            /// </summary>
            public LinkedListNode<DataValue> SecondEarlyBound { get; set; } = null!;

            /// <summary>
            /// The beginning of the slice.
            /// </summary>
            public LinkedListNode<DataValue> Begin { get; set; } = null!;

            /// <summary>
            /// The end of the slice.
            /// </summary>
            public LinkedListNode<DataValue> End { get; set; } = null!;

            /// <summary>
            /// The late bound for the slice.
            /// </summary>
            public LinkedListNode<DataValue> LateBound { get; set; } = null!;

            /// <summary>
            /// The last value which was processed.
            /// </summary>
            public LinkedListNode<DataValue> LastProcessedValue { get; set; } = null!;
        }

        /// <summary>
        /// Creates a new time slice to process.
        /// </summary>
        /// <param name="previousSlice">The previous processed slice.</param>
        /// <returns>The new time slice.</returns>
        protected TimeSlice CreateSlice(TimeSlice previousSlice)
        {
            var slice = new TimeSlice();

            // ensure slice is oriented from past to future even if request is going backwards.
            if (TimeFlowsBackward)
            {
                if (previousSlice == null)
                {
                    slice.EndTime = StartTime;
                }
                else
                {
                    slice.EndTime = previousSlice.StartTime;
                }

                slice.StartTime = slice.EndTime.SubtractMilliseconds(ProcessingInterval);

                // check for end of request.
                if (slice.StartTime < EndTime)
                {
                    slice.StartTime = EndTime;
                    slice.Partial = true;
                }
            }
            else
            {
                if (previousSlice == null)
                {
                    slice.StartTime = StartTime;
                }
                else
                {
                    slice.StartTime = previousSlice.EndTime;
                }

                slice.EndTime = slice.StartTime.AddMilliseconds(ProcessingInterval);

                // check for end of request.
                if (slice.EndTime > EndTime)
                {
                    slice.EndTime = EndTime;
                    slice.Partial = true;
                }
            }

            // update the slice with current data.
            UpdateSlice(slice);

            // values that only earlier intervals needed are not kept.
            if (!TimeFlowsBackward && previousSlice != null)
            {
                RemoveValuesBeforeSlice(slice);
            }

            return slice;
        }

        /// <summary>
        /// Creates a new time slice to process.
        /// </summary>
        /// <param name="slice">The slice to update.</param>
        /// <returns>True if the slice is complete.</returns>
        protected bool UpdateSlice(TimeSlice slice)
        {
            // check if nothing to do.
            if (m_values.First == null)
            {
                return slice.Complete;
            }

            // restart processing from where it left off.
            LinkedListNode<DataValue>? start = m_values.First;

            if (!TimeFlowsBackward && slice.LastProcessedValue != null)
            {
                start = slice.LastProcessedValue.Next;
            }

            // reset the begin bound each time we go through the values.
            if (TimeFlowsBackward)
            {
                slice.Begin = null!;
            }

            // initialize slice from value list.
            for (LinkedListNode<DataValue>? ii = start; ii != null; ii = ii.Next)
            {
                if (TimeFlowsBackward)
                {
                    // check if before the beginning of the slice.
                    if (CompareTimestamps(slice.StartTime, ii) >= 0)
                    {
                        if (IsBoundCandidate(ii.Value))
                        {
                            slice.SecondEarlyBound = slice.EarlyBound;
                            slice.EarlyBound = ii;
                        }

                        continue;
                    }

                    // check if after the end if the slice.
                    if (CompareTimestamps(slice.EndTime, ii) < 0)
                    {
                        if (IsBoundCandidate(ii.Value))
                        {
                            slice.LateBound = ii;
                            break;
                        }

                        continue;
                    }

                    // save first value in the slice.
                    slice.End ??= ii;

                    // save end of slice.
                    if (slice.Begin == null)
                    {
                        slice.Begin = ii;
                        slice.LastProcessedValue = ii;
                    }
                }
                else
                {
                    // check if before the beginning of the slice.
                    if (CompareTimestamps(slice.StartTime, ii) > 0)
                    {
                        if (IsBoundCandidate(ii.Value))
                        {
                            slice.SecondEarlyBound = slice.EarlyBound;
                            slice.EarlyBound = ii;
                            slice.LastProcessedValue = ii;
                        }

                        continue;
                    }

                    // check if after the end if the slice.
                    if (CompareTimestamps(slice.EndTime, ii) < 0)
                    {
                        if (IsBoundCandidate(ii.Value))
                        {
                            slice.LateBound = ii;
                            slice.LastProcessedValue = ii;
                            break;
                        }

                        continue;
                    }

                    // save first value in the slice.
                    slice.Begin ??= ii;

                    // save end of slice.
                    slice.End = ii;
                    slice.LastProcessedValue = ii;
                }
            }

            // check if no more data needs to be collected.
            LinkedListNode<DataValue> requiredBound;
            if (TimeFlowsBackward)
            {
                // only need second early bound if using sloped extrapolation and there is no late bound.
                if (Configuration.UseSlopedExtrapolation && slice.LateBound == null)
                {
                    requiredBound = slice.SecondEarlyBound;
                }
                else
                {
                    requiredBound = slice.EarlyBound;
                }
            }
            else
            {
                requiredBound = slice.LateBound;
            }

            // all done if required bound exists.
            if (requiredBound != null)
            {
                slice.Complete = true;
            }

            return slice.Complete;
        }

        /// <summary>
        /// Calculates the value for the timeslice.
        /// </summary>
        /// <param name="slice">The slice to process.</param>
        /// <returns>The processed value.</returns>
        protected virtual DataValue ComputeValue(TimeSlice slice)
        {
            return Interpolate(slice);
        }

        /// <summary>
        /// Calculate the interpolate aggregate for the timeslice.
        /// </summary>
        protected DataValue Interpolate(TimeSlice slice)
        {
            if (TimeFlowsBackward)
            {
                return Interpolate(slice.EndTime, slice);
            }

            return Interpolate(slice.StartTime, slice);
        }

        /// <summary>
        /// Return a value indicating there is no data in the time slice.
        /// </summary>
        protected DataValue GetNoDataValue(TimeSlice slice)
        {
            if (TimeFlowsBackward)
            {
                return GetNoDataValue(slice.EndTime);
            }

            return GetNoDataValue(slice.StartTime);
        }

        /// <summary>
        /// Returns the timestamp to use for the slice value.
        /// </summary>
        protected DateTimeUtc GetTimestamp(TimeSlice slice)
        {
            if (TimeFlowsBackward)
            {
                return slice.EndTime;
            }

            return slice.StartTime;
        }

        /// <summary>
        /// Return a value indicating there is no data in the time slice.
        /// </summary>
        protected DataValue GetNoDataValue(DateTimeUtc timestamp)
        {
            return new DataValue(Variant.Null, StatusCodes.BadNoData, timestamp, timestamp);
        }

        /// <summary>
        /// Interpolates a value at the timestamp.
        /// </summary>
        /// <param name="timestamp">The timestamp.</param>
        /// <param name="reference">The timeslice that contains the timestamp.</param>
        /// <returns>The interpolated value.</returns>
        protected DataValue Interpolate(DateTimeUtc timestamp, TimeSlice reference)
        {
            for (LinkedListNode<DataValue>? ii = m_values.First; ii != null; ii = ii.Next)
            {
                int comparison = CompareTimestamps(timestamp, ii);
                if (comparison == 0)
                {
                    // Part 13 §3.1.8: a non-Bad raw value at the timestamp is the bounding
                    // value; TreatUncertainAsBad does not apply to bounds (Mantis 11462).
                    if (IsBoundCandidate(ii.Value))
                    {
                        return ii.Value;
                    }
                    break;
                }
                if (comparison < 0)
                {
                    break;
                }
            }

            var slice = new TimeSlice { StartTime = timestamp, EndTime = timestamp };
            UpdateSlice(slice);

            // check for value at the timestamp.
            if (slice.Begin != null && IsBoundCandidate(slice.Begin.Value))
            {
                return slice.Begin.Value;
            }

            bool stepped = Stepped;

            DataValue dataValue;
            // check if the required bounds are available.
            if (!Stepped)
            {
                // check if sloped interpolation is possible.
                if (slice.EarlyBound != null && slice.LateBound != null)
                {
                    dataValue = SlopedInterpolate(
                        timestamp,
                        slice.EarlyBound.Value,
                        slice.LateBound.Value,
                        CastBoundsToSourceType);

                    if (!ReferenceEquals(slice.EarlyBound.Next, slice.LateBound))
                    {
                        dataValue = dataValue.WithStatus(dataValue.StatusCode
                            .WithCodeBits(StatusCodes.UncertainDataSubNormal));
                    }

                    return dataValue;
                }

                // check if extrapolation is possible.
                if (slice.EarlyBound != null)
                {
                    if (Configuration.UseSlopedExtrapolation &&
                        slice.SecondEarlyBound != null)
                    {
                        UsingExtrapolation = true;
                        dataValue = SlopedInterpolate(
                            timestamp,
                            slice.SecondEarlyBound.Value,
                            slice.EarlyBound.Value,
                            CastBoundsToSourceType);
                        dataValue = dataValue.WithStatus(dataValue.StatusCode
                            .WithCodeBits(StatusCodes.UncertainDataSubNormal));
                        return dataValue;
                    }

                    // do stepped extrapolation.
                    stepped = true;
                }
            }

            // do stepped interpolation.
            if (stepped && slice.EarlyBound != null)
            {
                dataValue = SteppedInterpolate(timestamp, slice.EarlyBound.Value);

                if (slice.EarlyBound.Next == null ||
                    CompareTimestamps(timestamp, slice.EarlyBound.Next) > 0)
                {
                    UsingExtrapolation = true;
                    dataValue = dataValue.WithStatus(dataValue.StatusCode
                        .WithCodeBits(StatusCodes.UncertainDataSubNormal));
                }

                return dataValue;
            }

            // no data found.
            return GetNoDataValue(timestamp);
        }

        /// <summary>
        /// Calculate the value at the timestamp using slopped interpolation.
        /// </summary>
        public static DataValue SteppedInterpolate(DateTimeUtc timestamp, DataValue earlyBound)
        {
            // can't interpolate if no start bound.
            if (StatusCode.IsBad(earlyBound.StatusCode))
            {
                return new DataValue(Variant.Null, StatusCodes.BadNoData, timestamp, timestamp);
            }

            var dataValue = new DataValue(
                earlyBound.WrappedValue,
                StatusCodes.Good,
                timestamp,
                timestamp);

            // update status code.
            if (StatusCode.IsBad(earlyBound.StatusCode))
            {
                dataValue = dataValue.WithStatus(StatusCodes.BadNoData);
            }

            // update status code.
            if (StatusCode.IsNotGood(earlyBound.StatusCode))
            {
                dataValue = dataValue.WithStatus(StatusCodes.UncertainDataSubNormal);
            }

            return dataValue.WithStatus(dataValue.StatusCode
                .WithAggregateBits(AggregateBits.Interpolated));
        }

        /// <summary>
        /// Calculate the value at the timestamp using slopped interpolation.
        /// </summary>
        public static DataValue SlopedInterpolate(
            DateTimeUtc timestamp,
            DataValue earlyBound,
            DataValue lateBound)
        {
            return SlopedInterpolate(timestamp, earlyBound, lateBound, true);
        }

        /// <summary>
        /// Calculate the value at the timestamp using slopped interpolation.
        /// </summary>
        /// <param name="timestamp">The timestamp to calculate.</param>
        /// <param name="earlyBound">The raw value before the timestamp.</param>
        /// <param name="lateBound">The raw value after the timestamp.</param>
        /// <param name="castToSourceType">
        /// True to convert the result to the data type of the early bound (Part 4 §7.7.3);
        /// false to return the calculated Double.
        /// </param>
        public static DataValue SlopedInterpolate(
            DateTimeUtc timestamp,
            DataValue earlyBound,
            DataValue lateBound,
            bool castToSourceType)
        {
            try
            {
                // can't interpolate if no start bound.
                if (StatusCode.IsBad(earlyBound.StatusCode))
                {
                    return new DataValue(Variant.Null, StatusCodes.BadNoData, timestamp, timestamp);
                }

                // revert to stepped if no end bound.
                if (StatusCode.IsBad(lateBound.StatusCode))
                {
                    DataValue dataValue2 = SteppedInterpolate(timestamp, earlyBound);

                    if (StatusCode.IsNotBad(dataValue2.StatusCode))
                    {
                        dataValue2 = dataValue2.WithStatus(dataValue2.StatusCode
                            .WithCodeBits(StatusCodes.UncertainDataSubNormal));
                    }

                    return dataValue2;
                }

                // convert to doubles.
                double earlyValue = CastToDouble(earlyBound);
                double lateValue = CastToDouble(lateBound);

                // do interpolation.
                var earlyTimestamp =
                    earlyBound.SourceTimestamp.ToDateTime();
                var lateTimestamp =
                    lateBound.SourceTimestamp.ToDateTime();
                double range =
                    (lateTimestamp - earlyTimestamp).TotalMilliseconds;
                double slope = (lateValue - earlyValue) / range;
                double calculatedValue =
                    (slope * (timestamp.ToDateTime() - earlyTimestamp).TotalMilliseconds) +
                    earlyValue;

                // convert back to original type.
                var dataValue = new DataValue(
                    castToSourceType
                        ? CastToOriginalType(calculatedValue, earlyBound)
                        : Variant.From(calculatedValue),
                    StatusCodes.Good,
                    timestamp,
                    timestamp);

                // update status code.
                if (StatusCode.IsNotGood(earlyBound.StatusCode) ||
                    StatusCode.IsNotGood(lateBound.StatusCode))
                {
                    dataValue = dataValue.WithStatus(StatusCodes.UncertainDataSubNormal);
                }

                return dataValue.WithStatus(dataValue.StatusCode
                    .WithAggregateBits(AggregateBits.Interpolated));
            }
            // exception occurs on data conversion errors.
            catch (Exception)
            {
                return new DataValue(
                    Variant.Null,
                    StatusCodes.BadTypeMismatch,
                    timestamp,
                    timestamp);
            }
        }

        /// <summary>
        /// Converts the value to a double for use in calculations (throws exceptions if conversion fails).
        /// </summary>
        protected static double CastToDouble(DataValue value)
        {
            return value.WrappedValue.ConvertToDouble().GetDouble();
        }

        /// <summary>
        /// Converts the value back to its original type (throws exceptions if conversion fails).
        /// </summary>
        protected static Variant CastToOriginalType(double value, DataValue original)
        {
            return Variant.From(value).ConvertTo(original.WrappedValue.TypeInfo.BuiltInType);
        }

        /// <summary>
        /// Returns the simple bound for the timestamp.
        /// </summary>
        protected DataValue GetSimpleBound(DateTimeUtc timestamp, TimeSlice slice)
        {
            // choose the start point
            LinkedListNode<DataValue>? start = slice.EarlyBound ?? m_values.First;

            // look for a raw value at or immediately before the timestamp.
            LinkedListNode<DataValue>? startBound = start;

            for (LinkedListNode<DataValue>? ii = start; ii != null; ii = ii.Next)
            {
                // check for an exact match.
                if (CompareTimestamps(timestamp, ii) == 0)
                {
                    return ii.Value.Copy();
                }

                // looking for an end bound.
                if (CompareTimestamps(timestamp, ii) < 0)
                {
                    // only can find an end bound.
                    if (ii.Previous == null)
                    {
                        return GetNoDataValue(timestamp);
                    }

                    startBound = ii.Previous;
                    break;
                }

                // update start bound.
                startBound = ii;
            }

            // check if no data found or if start bound is bad. Part 13 §3.1.9: only a Bad raw
            // value before the timestamp gives Bad_NoData, an Uncertain one gives an Uncertain
            // bound; TreatUncertainAsBad does not apply to bounds (Mantis 11462).
            if (startBound == null || !IsBoundCandidate(startBound.Value))
            {
                return GetNoDataValue(timestamp);
            }

            // look for an end bound.
            bool revertToStepped = false;
            LinkedListNode<DataValue>? endBound = startBound.Next;

            if (!Stepped)
            {
                if (endBound != null)
                {
                    // do sloped interpolation unless the raw value after the timestamp is Bad
                    // (Part 13 §3.1.9); an Uncertain one makes the bound Uncertain_DataSubNormal.
                    if (IsBoundCandidate(endBound.Value))
                    {
                        return SlopedInterpolate(
                            timestamp,
                            startBound.Value,
                            endBound.Value,
                            CastBoundsToSourceType);
                    }
                }

                // have to use stepped because end bound is not good.
                revertToStepped = true;
            }

            // check if end of data.
            if (startBound.Next == null)
            {
                return GetNoDataValue(timestamp);
            }

            // do stepped interpolation for all other cases.
            DataValue value = SteppedInterpolate(timestamp, startBound.Value);

            // need to make it uncertain if interpolation was required but not used.
            if (StatusCode.IsGood(value.StatusCode) && revertToStepped)
            {
                value = value.WithStatus(StatusCodes.UncertainDataSubNormal);
                value = value.WithStatus(value.StatusCode.WithAggregateBits(AggregateBits.Interpolated));
            }

            return value;
        }

        /// <summary>
        /// Finds the latest raw value with a timestamp at or before the specified time.
        /// </summary>
        /// <param name="timestamp">The time to search from.</param>
        /// <param name="value">The raw value when this method returns <c>true</c>.</param>
        /// <returns><c>true</c> if a raw value exists at or before the timestamp.</returns>
        protected bool TryGetRawValueAtOrBefore(DateTimeUtc timestamp, out DataValue value)
        {
            value = default;
            bool found = false;

            for (LinkedListNode<DataValue>? ii = m_values.First; ii != null; ii = ii.Next)
            {
                if (CompareTimestamps(timestamp, ii) < 0)
                {
                    break;
                }

                value = ii.Value;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Returns the values in the list with simple bounds.
        /// </summary>
        protected List<DataValue>? GetValuesWithSimpleBounds(TimeSlice slice)
        {
            // check if slice is beyond end of available data.
            if (CompareTimestamps(slice.StartTime, m_values.Last!) > 0 ||
                CompareTimestamps(slice.EndTime, m_values.First!) < 0)
            {
                return null;
            }

            var values = new List<DataValue>();

            // add the start point.
            DataValue startBound = GetSimpleBound(slice.StartTime, slice);

            if (!startBound.IsNull)
            {
                values.Add(startBound);
            }

            // initialize slice from value list.
            for (LinkedListNode<DataValue>? ii = slice.Begin; ii != null; ii = ii.Next)
            {
                if (CompareTimestamps(slice.EndTime, ii) <= 0)
                {
                    break;
                }

                if (CompareTimestamps(slice.StartTime, ii) < 0)
                {
                    values.Add(ii.Value);
                }
            }

            // add the end point.
            DataValue endBound = GetSimpleBound(slice.EndTime, slice);

            if (!endBound.IsNull)
            {
                values.Add(endBound);
            }

            return values;
        }

        /// <summary>
        /// Returns the values between the start time and the end time for the slice.
        /// </summary>
        protected List<DataValue>? GetValues(TimeSlice slice)
        {
            // check if slice is beyond end of available data.
            if (CompareTimestamps(slice.StartTime, m_values.Last!) > 0 ||
                CompareTimestamps(slice.EndTime, m_values.First!) < 0)
            {
                return null;
            }

            var values = new List<DataValue>();

            // initialize slice from value list.
            for (LinkedListNode<DataValue>? ii = slice.Begin; ii != null; ii = ii.Next)
            {
                if (TimeFlowsBackward)
                {
                    if (CompareTimestamps(slice.EndTime, ii) < 0)
                    {
                        break;
                    }

                    if (CompareTimestamps(slice.StartTime, ii) < 0)
                    {
                        values.Add(ii.Value);
                    }
                }
                else
                {
                    if (CompareTimestamps(slice.EndTime, ii) <= 0)
                    {
                        break;
                    }

                    if (CompareTimestamps(slice.StartTime, ii) <= 0)
                    {
                        values.Add(ii.Value);
                    }
                }
            }

            return values;
        }

        /// <summary>
        /// Returns the values in the list with interpolated bounds.
        /// </summary>
        protected List<DataValue>? GetValuesWithInterpolatedBounds(TimeSlice slice)
        {
            // check if slice is before the available data.
            if (CompareTimestamps(slice.EndTime, m_values.First!) < 0)
            {
                return null;
            }

            var values = new List<DataValue>();

            // add the start point.
            DataValue startBound = Interpolate(slice.StartTime, slice);

            if (!startBound.IsNull)
            {
                values.Add(startBound);
            }

            // initialize slice from value list.
            for (LinkedListNode<DataValue>? ii = slice.Begin; ii != null; ii = ii.Next)
            {
                if (CompareTimestamps(slice.EndTime, ii) <= 0)
                {
                    break;
                }

                if (CompareTimestamps(slice.StartTime, ii) <= 0)
                {
                    values.Add(ii.Value);
                }
            }

            // add the end point.
            DataValue endBound = Interpolate(slice.EndTime, slice);

            if (!endBound.IsNull)
            {
                values.Add(endBound);
            }

            return values;
        }

        /// <summary>
        /// A subset of a slice bounded by two raw data points.
        /// </summary>
        protected class SubRegion
        {
            /// <summary>
            /// The value at the start of the region.
            /// </summary>
            public double StartValue { get; set; }

            /// <summary>
            /// The value at the end of the region.
            /// </summary>
            public double EndValue { get; set; }

            /// <summary>
            /// The timestamp at the start of the region.
            /// </summary>
            public DateTimeUtc StartTime;

            /// <summary>
            /// The length of the region.
            /// </summary>
            public double Duration { get; set; }

            /// <summary>
            /// The status for the region.
            /// </summary>
            public StatusCode StatusCode;

            /// <summary>
            /// The data point at the start of the region.
            /// </summary>
            public DataValue DataPoint;
        }

        /// <summary>
        /// Returns the values in the list with simple bounds.
        /// </summary>
        protected List<SubRegion>? GetRegionsInValueSet(
            List<DataValue> values,
            bool ignoreBadData,
            bool useSteppedCalculations)
        {
            // nothing to do if no data.
            if (values == null)
            {
                return null;
            }

            SubRegion? currentRegion = null;
            var regions = new List<SubRegion>();

            for (int ii = 0; ii < values.Count; ii++)
            {
                double currentValue = 0;
                DateTimeUtc currentTime = values[ii].SourceTimestamp;
                StatusCode currentStatus = values[ii].StatusCode;

                // convert to doubles to facilitate numeric calculations.
                if (StatusCode.IsNotBad(currentStatus))
                {
                    try
                    {
                        currentValue = CastToDouble(values[ii]);
                    }
                    catch (Exception)
                    {
                        currentStatus = StatusCodes.BadTypeMismatch;
                    }
                }
                else
                {
                    // use the previous value if end of region is bad.
                    if (currentRegion != null)
                    {
                        currentValue = currentRegion.StartValue;
                    }
                }

                // some aggregates ignore bad data so remove them from the set.
                if (ignoreBadData)
                {
                    // always keep the first region.
                    if (currentRegion != null)
                    {
                        if (!IsGood(values[ii]))
                        {
                            // set the status to sub normal if bad end data ignored.
                            if (StatusCode.IsNotBad(currentRegion.StatusCode))
                            {
                                currentRegion.StatusCode = StatusCodes.UncertainDataSubNormal;
                            }

                            // skip everything but the endpoint.
                            if (ii < values.Count - 1)
                            {
                                continue;
                            }
                        }
                        else if (!useSteppedCalculations &&
                            StatusCode.IsNotGood(values[ii].StatusCode))
                        {
                            currentRegion.StatusCode = StatusCodes.UncertainDataSubNormal;
                        }
                    }
                }

                if (currentRegion != null)
                {
                    // if using stepped calculations the end value is not used.
                    if (useSteppedCalculations)
                    {
                        currentRegion.EndValue = currentRegion.StartValue;
                    }
                    // using interpolated calculations means the end affects the status of the current region.
                    else if (IsGood(values[ii]))
                    {
                        // handle case with uncertain end point.
                        if (StatusCode.IsNotGood(values[ii].StatusCode) &&
                            StatusCode.IsNotBad(currentRegion.StatusCode))
                        {
                            currentRegion.StatusCode = StatusCodes.UncertainDataSubNormal;
                        }

                        currentRegion.EndValue = currentValue;
                    }
                    else
                    {
                        if (StatusCode.IsNotBad(currentRegion.StatusCode))
                        {
                            currentRegion.StatusCode = StatusCodes.UncertainDataSubNormal;
                        }

                        if (ignoreBadData && StatusCode.IsNotBad(currentStatus))
                        {
                            currentRegion.EndValue = currentValue;
                        }
                    }

                    // if at end of data then duration is 1 tick.
                    // must be end of data if start of region is good yet end bound is bad.
                    if (!ignoreBadData &&
                        IsGood(currentRegion.DataPoint!) &&
                        currentStatus == StatusCodes.BadNoData &&
                        ii == values.Count - 1)
                    {
                        currentRegion.Duration = 1;
                    }
                    // calculate region span.
                    else
                    {
                        currentRegion.Duration = (currentTime - currentRegion.StartTime)
                            .TotalMilliseconds;
                    }

                    regions.Add(currentRegion);
                }

                // set uncertain status to bad if treat uncertain as bad is true (Part 13 §5.4.3.2.1:
                // Uncertain regions are included as Bad regions). Without ignoreBadData (Simple
                // Bounding Values) this applies to the first region too: an Uncertain start bound is
                // treated as any other Uncertain value in the interval (e.g. Table 55 "Bound
                // Uncertain"). With Interpolated Bounding Values an Uncertain start bound is used and
                // makes the result Uncertain (e.g. Table 54 "Bound Uncertain: NA").
                if (StatusCode.IsUncertain(currentStatus) &&
                    !IsGood(values[ii]) &&
                    (currentRegion != null || !ignoreBadData))
                {
                    currentStatus = StatusCodes.BadNoData;
                }

                // start a new region.
                currentRegion = new SubRegion
                {
                    StartValue = currentValue,
                    EndValue = currentValue,
                    StartTime = currentTime,
                    StatusCode = currentStatus,
                    DataPoint = values[ii]
                };
            }

            return regions;
        }

        /// <summary>
        /// Calculates the value based status code for the slice
        /// </summary>
        protected StatusCode GetValueBasedStatusCode(
            TimeSlice slice,
            List<DataValue> values,
            StatusCode statusCode)
        {
            return GetValueBasedStatusCode(slice, values, statusCode, false);
        }

        /// <summary>
        /// Calculates the value based status code for the slice.
        /// </summary>
        /// <param name="slice">The time slice.</param>
        /// <param name="values">The raw values in the slice.</param>
        /// <param name="statusCode">The status code to update.</param>
        /// <param name="goodValuesOnly">True for an aggregate whose definition uses only Good
        /// values: an Uncertain value then counts as non-Good whatever TreatUncertainAsBad is
        /// (Mantis 11495 ~0025874: the non-Good values affect the status).</param>
        protected StatusCode GetValueBasedStatusCode(
            TimeSlice slice,
            List<DataValue> values,
            StatusCode statusCode,
            bool goodValuesOnly)
        {
            return GetValueBasedStatusCode(slice, values, statusCode, goodValuesOnly, false);
        }

        /// <summary>
        /// Calculates the value based status code for the slice. <paramref name="hasResult"/> is true
        /// if the aggregate has a usable result even though no value may count as Good.
        /// </summary>
        private protected StatusCode GetValueBasedStatusCode(
            TimeSlice slice,
            List<DataValue> values,
            StatusCode statusCode,
            bool goodValuesOnly,
            bool hasResult)
        {
            bool uncertainIsBad = goodValuesOnly || Configuration.TreatUncertainAsBad;

            // compute the total good/bad/uncertain.
            double badCount = 0;
            double goodCount = 0;
            double totalCount = 0;

            for (int ii = 0; ii < values.Count; ii++)
            {
                totalCount++;

                if (StatusCode.IsBad(values[ii].StatusCode))
                {
                    badCount++;
                    continue;
                }

                if (StatusCode.IsGood(values[ii].StatusCode) ||
                    (!uncertainIsBad && StatusCode.IsUncertain(values[ii].StatusCode)))
                {
                    goodCount++;
                }
                else if (uncertainIsBad && StatusCode.IsUncertain(values[ii].StatusCode))
                {
                    badCount++;
                }
            }

            return GetPercentStatusCode(goodCount, badCount, totalCount, statusCode, hasResult);
        }

        /// <summary>
        /// Applies PercentDataGood and PercentDataBad to the Good and Bad share of an interval.
        /// </summary>
        /// <remarks>
        /// Part 13 §5.4.3.2.1: Bad if the Bad share is at least PercentDataBad, Good if the Good
        /// share is at least PercentDataGood, otherwise Uncertain_DataSubNormal. §4.2.1.2: if
        /// PercentDataGood equals 100 - PercentDataBad (e.g. 90/10 or 50/50) only the
        /// PercentDataGood calculation is used, so an interval below it is Uncertain and not Bad.
        /// The Annex A examples agree (TimeAverage2, Historian3: 60 % Bad with 50/50 is
        /// Uncertain_DataSubNormal). An interval without any Good data has nothing to derive a
        /// value from and stays Bad. The Good share alone does not tell this: with sloped
        /// interpolation a Good value followed by a Bad one starts an Uncertain region, so an
        /// interval can have a result but no Good duration. The caller then sets hasResult.
        /// </remarks>
        private StatusCode GetPercentStatusCode(
            double good,
            double bad,
            double total,
            StatusCode statusCode,
            bool hasResult)
        {
            if (total == 0)
            {
                return statusCode.WithCodeBits(StatusCodes.Good);
            }

            bool goodDecides = (good > 0 || hasResult) &&
                Configuration.PercentDataGood == 100 - Configuration.PercentDataBad;

            if (!goodDecides && bad > 0 && bad / total * 100 >= Configuration.PercentDataBad)
            {
                return statusCode.WithCodeBits(StatusCodes.Bad);
            }

            if (good / total * 100 >= Configuration.PercentDataGood)
            {
                return statusCode.WithCodeBits(StatusCodes.Good);
            }

            return statusCode.WithCodeBits(StatusCodes.UncertainDataSubNormal);
        }

        /// <summary>
        /// Calculates the status code for the slice
        /// </summary>
        protected StatusCode GetTimeBasedStatusCode(
            TimeSlice slice,
            List<DataValue> values,
            StatusCode defaultCode)
        {
            return GetTimeBasedStatusCode(slice, values, defaultCode, false);
        }

        /// <summary>
        /// Calculates the status code for the slice. <paramref name="hasResult"/> is true if the
        /// aggregate has a usable result even though no region may count as Good.
        /// </summary>
        private protected StatusCode GetTimeBasedStatusCode(
            TimeSlice slice,
            List<DataValue> values,
            StatusCode defaultCode,
            bool hasResult)
        {
            // get the regions in the slice.
            List<SubRegion>? regions = GetRegionsInValueSet(values, false, Stepped);

            if (regions == null || regions.Count == 0)
            {
                return StatusCodes.BadNoData;
            }

            return GetTimeBasedStatusCode(regions, defaultCode, hasResult);
        }

        /// <summary>
        /// Calculates the status code for the slice
        /// </summary>
        protected StatusCode GetTimeBasedStatusCode(List<SubRegion> regions, StatusCode statusCode)
        {
            return GetTimeBasedStatusCode(regions, statusCode, false);
        }

        /// <summary>
        /// Calculates the status code for the slice. <paramref name="hasResult"/> is true if the
        /// aggregate has a usable result even though no region may count as Good.
        /// </summary>
        private protected StatusCode GetTimeBasedStatusCode(
            List<SubRegion> regions,
            StatusCode statusCode,
            bool hasResult)
        {
            // check for empty set.
            if (regions == null || regions.Count == 0)
            {
                return StatusCodes.BadNoData;
            }

            // compute the total good/bad/uncertain.
            double badDuration = 0;
            double goodDuration = 0;
            double totalDuration = 0;

            foreach (SubRegion region in regions)
            {
                totalDuration += region.Duration;

                // Part 13 §5.4.3.2.1: Uncertain regions count as Bad when TreatUncertainAsBad
                // is true and as Good otherwise.
                if (StatusCode.IsBad(region.StatusCode) ||
                    (Configuration.TreatUncertainAsBad &&
                        StatusCode.IsUncertain(region.StatusCode)))
                {
                    badDuration += region.Duration;
                }
                else
                {
                    goodDuration += region.Duration;
                }
            }

            return GetPercentStatusCode(goodDuration, badDuration, totalDuration, statusCode, hasResult);
        }

        private static int FindFirstValueAtOrAfter(
            ArrayOf<DataValue> orderedValues,
            DateTimeUtc timestamp)
        {
            int low = 0;
            int high = orderedValues.Count;
            while (low < high)
            {
                int middle = low + ((high - low) / 2);
                if (orderedValues[middle].SourceTimestamp < timestamp)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            return low;
        }


        private static DataValue CreateAtTimeNoDataValue(
            DateTimeUtc timestamp)
        {
            return new DataValue(
                Variant.Null,
                StatusCodes.BadNoData,
                timestamp,
                timestamp);
        }

        private static DataValue MarkAtTimeUncertain(DataValue value)
        {
            return StatusCode.IsBad(value.StatusCode)
                ? value
                : value.WithStatus(value.StatusCode.WithCodeBits(
                    StatusCodes.UncertainDataSubNormal));
        }

        private readonly ILogger m_logger;
        private readonly LinkedList<DataValue> m_values;
        private bool m_hasDiscardedValues;
        private DateTimeUtc m_discardedFrom;
        private DateTimeUtc m_discardedTo;
        private readonly bool m_stepped;
        private bool m_nonNumericData;
        private DateTimeUtc m_startOfData;
        private DateTimeUtc m_endOfData;

        /// <summary>
        /// The timestamp of the earliest raw value that was accepted; the maximum time if there is
        /// none, for example because only placeholders were queued.
        /// </summary>
        internal DateTimeUtc StartOfData =>
            m_startOfData == DateTimeUtc.MinValue ? DateTimeUtc.MaxValue : m_startOfData;

        /// <summary>
        /// The timestamp of the latest raw value that was accepted; the minimum time if there is none.
        /// </summary>
        internal DateTimeUtc EndOfData => m_endOfData;
    }

    /// <summary>
    /// Source-generated log messages for AggregateCalculator.
    /// </summary>
    internal static partial class AggregateCalculatorLog
    {
        /// <summary>
        /// Logs the start time of the aggregate interval being computed.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.AggregateCalculator + 0, Level = LogLevel.Trace,
            Message = "Computing Aggregate {StartTime:HH:mm:ss.fff}")]
        public static partial void ComputingAggregateStartTimeHHMmSsFff(this ILogger logger, DateTimeUtc startTime);
    }
}
