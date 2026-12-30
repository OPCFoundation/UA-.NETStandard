// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Estimates the memory held by the values of a queued event, which the
    /// <see cref="EventQueueLease"/> charges in addition to the fixed cost of an event.
    /// </summary>
    internal static class EventValueSize
    {
        /// <summary>
        /// Returns the memory that the values of the event and its selected fields hold beyond
        /// <see cref="kIncluded"/>. The instance is counted with all its values, because the
        /// queue keeps it whatever was selected. A field counts only when it is not a value of
        /// the instance itself or of an earlier field. Of an <see cref="IFilterTarget"/> of the application only the
        /// selected fields are counted, because it does not tell what else it holds.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="handle">The instance the fields were selected from, if any.</param>
        /// <param name="fields">The selected fields.</param>
        /// <returns>
        /// The number of bytes, zero for an event with small values, or
        /// <see cref="RetainedSizeEncoder.kUnknownSize"/> when some of the values cannot be visited.
        /// </returns>
        public static long Measure(ISystemContext context, object? handle, ArrayOf<Variant> fields)
        {
            if (handle is FilteredRetainTarget wrapper)
            {
                handle = wrapper.Target;
            }

            long instanceSize = MeasureInstance(context, handle);
            long size = instanceSize;
            ReadOnlySpan<Variant> values = fields.Span;
            for (int ii = 0; ii < values.Length && size < RetainedSizeEncoder.kUnknownSize; ii++)
            {
                size += RetainedSizeEncoder.Estimate(values[ii]);
                if (size > kIncluded)
                {
                    // only now it matters which fields share their value with something else.
                    size = instanceSize + MeasureOwnValues(context, handle, values);
                    break;
                }
            }
            return size >= RetainedSizeEncoder.kUnknownSize
                ? RetainedSizeEncoder.kUnknownSize
                : Math.Max(0, size - kIncluded);
        }

        private static long MeasureInstance(ISystemContext context, object? handle)
        {
            return handle switch
            {
                InstanceStateSnapshot snapshot => snapshot.EstimateValueSize(),
                NodeState node => RetainedSizeEncoder.EstimateValues(context, node),
                _ => 0
            };
        }

        private static long MeasureOwnValues(
            ISystemContext context,
            object? handle,
            ReadOnlySpan<Variant> values)
        {
            using RetainedValues held = RetainedValues.Rent();
            switch (handle)
            {
                case InstanceStateSnapshot snapshot:
                    snapshot.HoldValues(held);
                    break;
                case NodeState node:
                    RetainedSizeEncoder.HoldValues(context, node, held);
                    break;
            }
            long size = 0;
            for (int ii = 0; ii < values.Length && size < RetainedSizeEncoder.kUnknownSize; ii++)
            {
                size += held.Add(values[ii]);
            }
            return size;
        }

        /// <summary>
        /// The size of the values that <see cref="EventQueueLease.kEventOverhead"/> covers.
        /// </summary>
        internal const int kIncluded = 1024;
    }
}
