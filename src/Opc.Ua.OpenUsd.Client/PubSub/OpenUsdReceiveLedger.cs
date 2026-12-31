// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.OpenUsd.Client.PubSub
{
    /// <summary>
    /// Tracks decoded JSON-Minimal messages for one already admitted native partition and generation.
    /// The caller serializes access, and creates a new ledger on restart or interpretation replacement.
    /// Neither cyclic baseline tracking nor event deduplication caches fields for replay.
    /// </summary>
    internal sealed partial class OpenUsdReceiveLedger
    {
        /// <summary>
        /// Creates a ledger bound to the exact admission instance supplied by the caller.
        /// </summary>
        internal OpenUsdReceiveLedger(
            Admission admission,
            TimeProvider clock,
            TimeSpan receiveTimeout,
            int identityCapacity)
        {
            m_admission = admission.ThrowIfNull(nameof(admission));
            m_clock = clock.ThrowIfNull(nameof(clock));
            if (receiveTimeout <= TimeSpan.Zero || receiveTimeout.Ticks > TimeSpan.MaxValue.Ticks / 2)
            {
                throw new ArgumentOutOfRangeException(nameof(receiveTimeout));
            }
            if (identityCapacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(identityCapacity));
            }

            m_expiry = receiveTimeout + receiveTimeout;
            m_identityCapacity = identityCapacity;
        }

        /// <summary>
        /// Gets the last accepted data sequence; a keepalive never sets it.
        /// </summary>
        internal uint? LastDataSequence { get; private set; }

        /// <summary>
        /// Gets the monotonic acceptance time of the last accepted frame or keepalive.
        /// </summary>
        internal long? LastAcceptedTimestamp { get; private set; }

        /// <summary>
        /// Gets whether a keyframe has established a baseline that has not since been lost.
        /// </summary>
        internal bool HasBaseline { get; private set; }

        /// <summary>
        /// Captures the monotonic receipt instant before any asynchronous retrieval or validation.
        /// </summary>
        internal long CaptureReceiptTimestamp()
        {
            return m_clock.GetTimestamp();
        }

        /// <summary>
        /// Discards expired native sequence and cyclic baseline state. Event identity is not expired by silence.
        /// </summary>
        internal void Expire()
        {
            ExpireAt(m_clock.GetTimestamp());
        }

        /// <summary>
        /// Accepts only decoded facts accompanied by the exact prior admission, or reports why they were not
        /// accepted. A null admission represents failed correlation, ancestry, schema or deployment admission.
        /// No source URI resolution or target mapping takes place here.
        /// </summary>
        internal Outcome Accept(
            Admission? admission,
            in Frame frame,
            long receivedTimestamp,
            out Receipt? receipt)
        {
            receipt = null;
            if (!ReferenceEquals(admission, m_admission) ||
                frame.PublisherId.TypeInfo != m_admission.PublisherId.TypeInfo ||
                frame.PublisherId != m_admission.PublisherId ||
                frame.WriterId != m_admission.WriterId)
            {
                return Outcome.NotAdmitted;
            }
            if (!HasCompatibleShape(frame))
            {
                return Outcome.IncompatibleFrame;
            }

            long now = m_clock.GetTimestamp();
            if (m_clock.GetElapsedTime(receivedTimestamp, now) < TimeSpan.Zero)
            {
                return Outcome.IncompatibleFrame;
            }
            bool keepAlive = frame.Kind == FrameKind.KeepAlive;
            var identity = (frame.Source, frame.Id);
            EventOccurrence? occurrence = null;
            if (m_admission.Event is { } selection)
            {
                if (!selection.TryReadOccurrence(frame.Fields, out EventOccurrence decoded))
                {
                    return Outcome.InvalidEventOccurrence;
                }
                Outcome identityOutcome = CheckEventIdentity(identity, decoded);
                if (identityOutcome != Outcome.Accepted)
                {
                    return identityOutcome;
                }
                occurrence = decoded;
            }

            ExpireAt(now);
            if (keepAlive && m_keepAlives.Contains(identity))
            {
                return Outcome.DuplicateKeepAlive;
            }

            // Part 14 UInt32 comparison is relative to the next expected sequence, including zero.
            uint distance = 0;
            if (LastDataSequence is uint last)
            {
                distance = unchecked(frame.Sequence - 1 - last);
                if (distance > 0xC0000000U)
                {
                    return Outcome.OlderOrEqual;
                }
                if (distance >= 0x40000000U)
                {
                    return Outcome.InvalidSequence;
                }
            }
            if (keepAlive && m_keepAlives.Count == m_identityCapacity)
            {
                // Do not accept an identity we cannot retain for the full deduplication interval.
                return Outcome.KeepAliveCapacityExceeded;
            }

            bool gap = distance != 0;
            ArrayOf<Field> eligible = SelectEligibleFields(frame);
            if (occurrence is { } acceptedEvent)
            {
                occurrence = RecordAcceptedEvent(identity, acceptedEvent);
            }
            HasBaseline = frame.Kind == FrameKind.Key || (HasBaseline && !gap);
            LastAcceptedTimestamp = now;
            if (keepAlive)
            {
                m_keepAlives.Add(identity);
                m_keepAliveHistory.Enqueue((identity, now));
            }
            else
            {
                LastDataSequence = frame.Sequence;
            }

            receipt = new Receipt(
                m_admission, receivedTimestamp, frame.Kind, frame.Sequence, gap, HasBaseline, eligible, occurrence);
            return Outcome.Accepted;
        }

        private bool HasCompatibleShape(in Frame frame)
        {
            if (string.IsNullOrEmpty(frame.Source) ||
                string.IsNullOrEmpty(frame.Id) ||
                frame.MessageStatus.Code > int.MaxValue)
            {
                return false;
            }

            int count = frame.Fields.Count;
            if (m_admission.Event is not null)
            {
                if (frame.Kind != FrameKind.Event || count != m_admission.FieldCount)
                {
                    return false;
                }
            }
            else
            {
                switch (frame.Kind)
                {
                    case FrameKind.KeepAlive:
                        return count == 0;
                    case FrameKind.Key when count == m_admission.FieldCount:
                    case FrameKind.Delta when count > 0 && count <= m_admission.FieldCount:
                        break;
                    default:
                        return false;
                }
            }

            int previous = -1;
            foreach (Field field in frame.Fields)
            {
                if (field.Ordinal <= previous || field.Ordinal >= m_admission.FieldCount)
                {
                    return false;
                }
                previous = field.Ordinal;
            }
            return true;
        }

        private static ArrayOf<Field> SelectEligibleFields(in Frame frame)
        {
            if (frame.Fields.Count == 0 || !StatusCode.IsGood(frame.MessageStatus))
            {
                // Uncertain message status also makes otherwise Good RawData fields ineligible.
                return [];
            }

            var eligible = new List<Field>();
            foreach (Field field in frame.Fields)
            {
                if (field.Value.IsGood && field.Value.WrappedValue != Variant.Null)
                {
                    eligible.Add(new Field(field.Ordinal, field.Value.Copy()));
                }
            }
            return eligible;
        }

        private void ExpireAt(long now)
        {
            if (LastAcceptedTimestamp is long last && m_clock.GetElapsedTime(last, now) >= m_expiry)
            {
                LastAcceptedTimestamp = null;
                LastDataSequence = null;
                HasBaseline = false;
                m_keepAlives.Clear();
                m_keepAliveHistory.Clear();
                return;
            }
            while (m_keepAliveHistory.Count != 0)
            {
                ((string Source, string Id) identity, long accepted) = m_keepAliveHistory.Peek();
                if (m_clock.GetElapsedTime(accepted, now) < m_expiry)
                {
                    break;
                }
                m_keepAliveHistory.Dequeue();
                m_keepAlives.Remove(identity);
            }
        }

        /// <summary>
        /// The caller's identity token for one positively admitted interpretation and installed generation.
        /// Create only after validating the exact closure, edition, writer, field interpretation and target.
        /// Equal writer and field count do not make separately installed generations interchangeable.
        /// </summary>
        internal sealed class Admission
        {
            /// <summary>
            /// Records the typed publisher, resolved numeric writer and configured ordered field count.
            /// </summary>
            internal Admission(Variant publisherId, ushort writerId, int fieldCount, EventSelection? @event = null)
            {
                if (!publisherId.TypeInfo.IsScalar || publisherId == Variant.Null)
                {
                    throw new ArgumentException("A typed publisher identity is required.", nameof(publisherId));
                }
                if (writerId is 0 or > 32767)
                {
                    throw new ArgumentOutOfRangeException(nameof(writerId));
                }
                if (fieldCount <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(fieldCount));
                }
                if (@event is not null && !@event.FitsFieldCount(fieldCount))
                {
                    throw new ArgumentException(
                        "The selected event identity fields must fit the form.", nameof(@event));
                }

                PublisherId = publisherId;
                WriterId = writerId;
                FieldCount = fieldCount;
                Event = @event;
            }

            /// <summary>
            /// Gets the type-preserving native PublisherId.
            /// </summary>
            internal Variant PublisherId { get; }

            /// <summary>
            /// Gets the resolved numeric writer ID, not its alias.
            /// </summary>
            internal ushort WriterId { get; }

            /// <summary>
            /// Gets the configured number of ordered field slots.
            /// </summary>
            internal int FieldCount { get; }

            /// <summary>
            /// Gets the effective event selection, or null for a cyclic form.
            /// </summary>
            internal EventSelection? Event { get; }
        }

        /// <summary>
        /// A present whole field in the admitted interpretation, at its configured native ordinal.
        /// </summary>
        internal readonly record struct Field(int Ordinal, DataValue Value);

        /// <summary>
        /// Decoded facts from one message, not proof of wire or schema admission. Field ordinals must
        /// already be in native order. Source and ID are exact CloudEvents strings, not native partition keys.
        /// </summary>
        internal readonly record struct Frame(
            FrameKind Kind,
            uint Sequence,
            Variant PublisherId,
            ushort WriterId,
            string Source,
            string Id,
            StatusCode MessageStatus,
            ArrayOf<Field> Fields);

        /// <summary>
        /// The accepted receipt and its present Good non-null fields, prior to target/conversion validation.
        /// ReceivedTimestamp is local monotonic time and is not a measurement timestamp.
        /// </summary>
        internal sealed record Receipt(
            Admission Admission,
            long ReceivedTimestamp,
            FrameKind Kind,
            uint Sequence,
            bool Gap,
            bool HasBaseline,
            ArrayOf<Field> EligibleFields,
            EventOccurrence? Occurrence);

        /// <summary>
        /// Native frame kinds. The admitted form determines which kinds are permitted.
        /// </summary>
        internal enum FrameKind
        {
            Key = 1,
            Delta,
            KeepAlive,
            Event
        }

        /// <summary>
        /// The outcome of processing one candidate against the ledger.
        /// </summary>
        internal enum Outcome
        {
            Accepted,
            NotAdmitted,
            IncompatibleFrame,
            OlderOrEqual,
            InvalidSequence,
            DuplicateKeepAlive,
            KeepAliveCapacityExceeded,
            InvalidEventOccurrence,
            DuplicateDelivery,
            DuplicateOccurrence,
            ConflictingEventIdentity,
            EventIdentityCapacityExceeded
        }

        private readonly Admission m_admission;
        private readonly TimeProvider m_clock;
        private readonly TimeSpan m_expiry;
        private readonly int m_identityCapacity;
        private readonly HashSet<(string Source, string Id)> m_keepAlives = [];
        private readonly Queue<((string Source, string Id) Identity, long Accepted)> m_keepAliveHistory = [];
    }
}
