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
        /// the instance itself.
        /// </summary>
        /// <param name="handle">The instance the fields were selected from, if any.</param>
        /// <param name="fields">The selected fields.</param>
        /// <returns>The number of bytes, zero for an event with small values.</returns>
        public static int Measure(object? handle, ArrayOf<Variant> fields)
        {
            if (handle is FilteredRetainTarget wrapper)
            {
                handle = wrapper.Target;
            }

            long instanceSize = MeasureInstance(handle);
            long size = instanceSize;
            ReadOnlySpan<Variant> values = fields.Span;
            for (int ii = 0; ii < values.Length; ii++)
            {
                size += RetainedSizeEncoder.Estimate(values[ii]);
                if (size > kIncluded)
                {
                    // only now it matters which fields share their value with the instance.
                    size = instanceSize + MeasureOwnValues(handle, values);
                    break;
                }
            }
            return (int)Math.Min(int.MaxValue, Math.Max(0, size - kIncluded));
        }

        private static long MeasureInstance(object? handle)
        {
            return handle switch
            {
                InstanceStateSnapshot snapshot => snapshot.EstimateValueSize(),
                // events do not use the context to return their children.
                NodeState node => RetainedSizeEncoder.EstimateValues(null!, node),
                _ => 0
            };
        }

        private static long MeasureOwnValues(object? handle, ReadOnlySpan<Variant> values)
        {
            long size = 0;
            for (int ii = 0; ii < values.Length; ii++)
            {
                object? reference = values[ii].StoredReference;
                if (reference != null && !HoldsValue(handle, reference))
                {
                    size += RetainedSizeEncoder.Estimate(values[ii]);
                }
            }
            return size;
        }

        private static bool HoldsValue(object? handle, object reference)
        {
            return handle switch
            {
                InstanceStateSnapshot snapshot => snapshot.HoldsValue(reference),
                NodeState node => RetainedSizeEncoder.HoldsValue(null!, node, reference),
                _ => false
            };
        }

        /// <summary>
        /// The size of the values that <see cref="EventQueueLease.kEventOverhead"/> covers.
        /// </summary>
        internal const int kIncluded = 1024;
    }
}
