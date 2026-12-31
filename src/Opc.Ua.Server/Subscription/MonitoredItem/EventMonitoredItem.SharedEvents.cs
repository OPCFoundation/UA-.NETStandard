// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Evaluation of a reported event that is shared by the event monitored items with an
    /// equal filter.
    /// </summary>
    /// <remarks>
    /// The where clause result and the select clause values of an event depend only on the
    /// event, the filter and the preferred locales of the session; the server tables in the
    /// filter context are the same for every item. Items with an equal filter therefore get
    /// the same result, which the event consumer of a notifier computes once per event and
    /// hands to every item of the group. What stays per item: the duplicate check, the
    /// permission check, filtered retain, the queue (overflow, size) and the
    /// <see cref="EventFieldList"/> with the item's client handle.
    /// </remarks>
    public sealed partial class EventMonitoredItem
    {
        /// <summary>
        /// Returns the key of the group of items that can share the evaluation of an event
        /// with this item, or <c>null</c> when the item has no event filter to group by.
        /// </summary>
        /// <remarks>
        /// Reads the filter and the locales without the item lock, which Publish holds: the
        /// references are read atomically, and a key that no longer matches the item when
        /// the event is queued is ignored there (see <see cref="SharedEventFilterKey.Matches"/>).
        /// Only the event consumer of the item's notifier calls this.
        /// </remarks>
        internal SharedEventFilterKey? GetSharedEventFilterKey()
        {
            if (m_eventQueueHandler == null || FilterToUse is not EventFilter filter)
            {
                return null;
            }

            string[]? preferredLocales = m_subscription?.Session?.PreferredLocales;
            SharedEventFilterKey? key = m_sharedEventFilterKey;
            if (key == null || !key.Matches(filter, preferredLocales))
            {
                key = new SharedEventFilterKey(filter, preferredLocales);
                m_sharedEventFilterKey = key;
            }
            return key;
        }

        /// <summary>
        /// Adds an event to the queue through <see cref="QueueEvent(IFilterTarget)"/>, which
        /// takes the where clause result and the field values from the evaluation shared by
        /// the items of the group <paramref name="key"/>.
        /// </summary>
        /// <remarks>
        /// The evaluation is offered to <see cref="QueueEvent(IFilterTarget, bool)"/> for the
        /// duration of the call, in a scope that only this item can take, and only for this
        /// event. The event goes through the same queueing path as an event queued directly,
        /// so the shared evaluation changes the cost of the call, not its result. An item
        /// whose filter or session locales changed since the event was grouped evaluates
        /// the event itself.
        /// </remarks>
        internal void QueueSharedEvent(
            IFilterTarget instance,
            SharedEventFilterKey key,
            SharedEventEvaluation evaluation,
            NodeManagerGeneration? admittedGeneration = null,
            bool? bypassFilter = null)
        {
            lock (m_lock)
            {
                SharedEventScope previous = t_sharedEvent;
                t_sharedEvent = new SharedEventScope(this, instance, key, evaluation);
                try
                {
                    QueueAdmittedEvent(instance, admittedGeneration, bypassFilter);
                }
                finally
                {
                    t_sharedEvent = previous;
                }
            }
        }

        /// <summary>
        /// Takes the shared evaluation offered by <see cref="QueueSharedEvent"/> for
        /// <paramref name="instance"/> queued to this item, if any.
        /// </summary>
        private SharedEventEvaluation? TakeSharedEvaluation(
            IFilterTarget instance,
            out SharedEventFilterKey? key)
        {
            SharedEventScope scope = t_sharedEvent;
            if (!ReferenceEquals(scope.Item, this) || !ReferenceEquals(scope.Instance, instance))
            {
                key = null;
                return null;
            }

            t_sharedEvent = default;
            key = scope.Key;
            return scope.Evaluation;
        }

        /// <summary>
        /// A shared evaluation offered to one item for one event.
        /// </summary>
        private readonly struct SharedEventScope
        {
            public SharedEventScope(
                EventMonitoredItem item,
                IFilterTarget instance,
                SharedEventFilterKey key,
                SharedEventEvaluation evaluation)
            {
                Item = item;
                Instance = instance;
                Key = key;
                Evaluation = evaluation;
            }

            public EventMonitoredItem? Item { get; }

            public IFilterTarget? Instance { get; }

            public SharedEventFilterKey? Key { get; }

            public SharedEventEvaluation? Evaluation { get; }
        }

        [ThreadStatic]
        private static SharedEventScope t_sharedEvent;

        /// <summary>
        /// This item's source admission, carried into the QueueEvent call while its lock is held.
        /// </summary>
        private NodeManagerGeneration? m_admittedSourceGeneration;

        private SharedEventFilterKey? m_sharedEventFilterKey;

        /// <summary>
        /// The filter and preferred locales an event monitored item evaluates events with,
        /// compared by value.
        /// </summary>
        /// <remarks>
        /// Every item has its own filter instance, so equal filters are told apart by value.
        /// A key remembers the key it was found equal to, so after the first event the
        /// keys of a group compare by reference.
        /// </remarks>
        internal sealed class SharedEventFilterKey : IEquatable<SharedEventFilterKey>
        {
            /// <summary>
            /// Creates the key of <paramref name="filter"/> evaluated for a session with
            /// <paramref name="preferredLocales"/>.
            /// </summary>
            public SharedEventFilterKey(EventFilter filter, string[]? preferredLocales)
            {
                Filter = filter;
                PreferredLocales = preferredLocales;

                var hash = new HashCode();
                hash.Add(filter);
                if (preferredLocales != null)
                {
                    foreach (string locale in preferredLocales)
                    {
                        hash.Add(locale, StringComparer.Ordinal);
                    }
                }
                m_hashCode = hash.ToHashCode();
            }

            /// <summary>
            /// The filter the key was created for.
            /// </summary>
            public EventFilter Filter { get; }

            /// <summary>
            /// The preferred locales the key was created for.
            /// </summary>
            public string[]? PreferredLocales { get; }

            /// <summary>
            /// Whether the key was created for these instances of the filter and locales.
            /// </summary>
            public bool Matches(EventFilter filter, string[]? preferredLocales)
            {
                return ReferenceEquals(Filter, filter) &&
                    ReferenceEquals(PreferredLocales, preferredLocales);
            }

            /// <inheritdoc/>
            public bool Equals(SharedEventFilterKey? other)
            {
                if (ReferenceEquals(this, other))
                {
                    return true;
                }

                if (other is null || m_hashCode != other.m_hashCode)
                {
                    return false;
                }

                SharedEventFilterKey representative = Representative;
                if (ReferenceEquals(representative, other.Representative))
                {
                    return true;
                }

                if (!LocalesEqual(PreferredLocales, other.PreferredLocales) ||
                    !Filter.IsEqual(other.Filter))
                {
                    t_mismatches++;
                    return false;
                }

                // a dictionary compares the key it holds with the key it is asked for, so
                // the asked key adopts the representative of the held one: the held key of
                // a group stays stable and every other key of the group compares by
                // reference from the next event on.
                Volatile.Write(ref other.m_equivalent, representative);
                return true;
            }

            /// <summary>
            /// The key this key compares by reference with, after it was found equal to it.
            /// </summary>
            internal SharedEventFilterKey Representative => Volatile.Read(ref m_equivalent) ?? this;

            /// <summary>
            /// How often the current thread found two keys with the same hash code different.
            /// A lookup runs on one thread and reads the difference to count the groups it
            /// compared. The count is not kept in the keys, because lookups of other events
            /// use the same keys at the same time.
            /// </summary>
            internal static int Mismatches => t_mismatches;

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as SharedEventFilterKey);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return m_hashCode;
            }

            private static bool LocalesEqual(string[]? left, string[]? right)
            {
                if (ReferenceEquals(left, right))
                {
                    return true;
                }

                if (left == null || right == null || left.Length != right.Length)
                {
                    return false;
                }

                for (int ii = 0; ii < left.Length; ii++)
                {
                    if (!string.Equals(left[ii], right[ii], StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
                return true;
            }

            [ThreadStatic]
            private static int t_mismatches;

            private readonly int m_hashCode;
            private SharedEventFilterKey? m_equivalent;
        }

        /// <summary>
        /// The evaluations of one event, one per group of items with an equal filter.
        /// </summary>
        /// <remarks>
        /// Different filters can have the same hash code, because the hash code of a value
        /// of a filter is not unique. At most <see cref="MaxGroupsPerHashCode"/> groups are
        /// kept per hash code, so a lookup compares a bounded number of filters. An item
        /// whose filter finds no group within that bound gets an evaluation of its own,
        /// which gives the same result as a shared one.
        /// The dictionary is only created for an event with a second group. A mutable value
        /// used by the one thread that looks up the groups of an event: pass it by reference.
        /// </remarks>
        internal struct SharedEventEvaluations
        {
            /// <summary>
            /// The most groups with the same hash code, and with it the most filters
            /// compared by value per lookup.
            /// </summary>
            internal const int MaxGroupsPerHashCode = 4;

            /// <summary>
            /// Returns the evaluation of the group with the filter and locales of
            /// <paramref name="key"/>.
            /// </summary>
            public SharedEventEvaluation GetOrAdd(SharedEventFilterKey key)
            {
                if (m_groups == null)
                {
                    if (m_firstKey == null)
                    {
                        m_firstKey = key;
                        return m_firstEvaluation = new SharedEventEvaluation();
                    }
                    if (m_firstKey.Equals(key))
                    {
                        return m_firstEvaluation!;
                    }
                    m_groups = new Dictionary<SharedEventFilterKey, SharedEventEvaluation>
                    {
                        [m_firstKey] = m_firstEvaluation!
                    };
                }

                int mismatches = SharedEventFilterKey.Mismatches;
                if (!m_groups.TryGetValue(key, out SharedEventEvaluation? evaluation))
                {
                    evaluation = new SharedEventEvaluation();
                    if (SharedEventFilterKey.Mismatches - mismatches < MaxGroupsPerHashCode)
                    {
                        m_groups.Add(key, evaluation);
                    }
                }
                return evaluation;
            }

            private SharedEventFilterKey? m_firstKey;
            private SharedEventEvaluation? m_firstEvaluation;
            private Dictionary<SharedEventFilterKey, SharedEventEvaluation>? m_groups;
        }

        /// <summary>
        /// The evaluation of one event for one group of items with an equal filter. The
        /// where clause and the select clauses are evaluated when the first item needs them;
        /// the items can queue the event on different threads.
        /// </summary>
        internal sealed class SharedEventEvaluation
        {
            /// <summary>
            /// Returns whether the event passes the where clause of the group.
            /// </summary>
            public bool PassesWhereClause(
                IFilterContext context,
                EventFilter filter,
                IFilterTarget instance)
            {
                int state = Volatile.Read(ref m_whereClause);
                if (state == 0)
                {
                    lock (m_lock)
                    {
                        state = m_whereClause;
                        if (state == 0)
                        {
                            state = filter.WhereClause.Evaluate(context, instance) ? 1 : -1;
                            Volatile.Write(ref m_whereClause, state);
                        }
                    }
                }
                return state > 0;
            }

            /// <summary>
            /// Returns the field values of the event for the select clauses of the group.
            /// </summary>
            /// <remarks>
            /// The array is shared by the items of the group and must not be modified. When
            /// a field holds a <see cref="StatusResult"/>, which publishing rewrites with the
            /// diagnostics mask and string table of the publishing session, every item gets
            /// its own copy with its own instances of those fields, as a read of the event
            /// node gave it before the evaluation was shared.
            /// </remarks>
            public Variant[] GetEventFields(
                EventMonitoredItem item,
                FilterContext context,
                EventFilter filter,
                IFilterTarget instance)
            {
                Variant[]? fields = Volatile.Read(ref m_fields);
                if (fields == null)
                {
                    lock (m_lock)
                    {
                        fields = m_fields;
                        if (fields == null)
                        {
                            fields = item.EvaluateEventFields(context, filter, instance);
                            m_copyPerItem = ContainsStatusResult(fields);
                            Volatile.Write(ref m_fields, fields);
                        }
                    }
                }
                return m_copyPerItem ? CopyStatusResults(fields) : fields;
            }

            private static bool ContainsStatusResult(Variant[] fields)
            {
                foreach (Variant field in fields)
                {
                    if (IsStatusResult(field))
                    {
                        return true;
                    }
                }
                return false;
            }

            private static bool IsStatusResult(Variant field)
            {
                StatusResult status;
                return field.TryGetStructure(out status!);
            }

            private static Variant[] CopyStatusResults(Variant[] fields)
            {
                var copy = new Variant[fields.Length];
                for (int ii = 0; ii < fields.Length; ii++)
                {
                    copy[ii] = IsStatusResult(fields[ii])
                        ? CoreUtils.Clone(fields[ii])
                        : fields[ii];
                }
                return copy;
            }

            /// <summary>
            /// Returns the admission stamp of the shared field values, created once for the
            /// group, or <c>null</c> when <paramref name="fields"/> is an item's own copy or
            /// the event has no sealed identity (the item then stamps its fields itself).
            /// </summary>
            public object? GetFieldsStamp(EventManager manager, IFilterTarget instance, Variant[] fields)
            {
                if (!ReferenceEquals(fields, Volatile.Read(ref m_fields)))
                {
                    return null;
                }
                object? stamp = Volatile.Read(ref m_stamp);
                if (stamp == null)
                {
                    // two items may create a stamp at the same time; both are equivalent.
                    stamp = manager.CreateSharedEventFieldsStamp(instance, fields) ?? s_noStamp;
                    stamp = Interlocked.CompareExchange(ref m_stamp, stamp, null) ?? stamp;
                }
                return ReferenceEquals(stamp, s_noStamp) ? null : stamp;
            }

            /// <summary>
            /// Returns the event with the size of its values, which is determined once for the
            /// group. An event with an item's own copy of the <paramref name="fields"/> is
            /// returned as it is; the queue of the item measures it.
            /// </summary>
            public QueuedEvent WithValueSize(ISystemContext context, QueuedEvent queuedEvent, Variant[] fields)
            {
                if (!ReferenceEquals(fields, Volatile.Read(ref m_fields)))
                {
                    return queuedEvent;
                }
                long size = Volatile.Read(ref m_valueSize);
                if (size < 0)
                {
                    // two items may measure at the same time; both get the same result.
                    size = EventValueSize.Measure(context, queuedEvent.Handle, queuedEvent.EventFields);
                    Volatile.Write(ref m_valueSize, size);
                }
                return queuedEvent.WithValueSize(size);
            }

            private static readonly object s_noStamp = new();
            private readonly Lock m_lock = new();
            private int m_whereClause;
            private Variant[]? m_fields;
            private bool m_copyPerItem;
            private object? m_stamp;
            private long m_valueSize = -1;
        }
    }
}
