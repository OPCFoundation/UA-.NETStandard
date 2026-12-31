// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.OpenUsd.Client.PubSub
{
    internal sealed partial class OpenUsdReceiveLedger
    {
        private Outcome CheckEventIdentity((string Source, string Id) delivery, in EventOccurrence occurrence)
        {
            ByteString eventId = occurrence.Identity.EventId;
            bool knownDelivery = m_eventDeliveries.TryGetValue(delivery, out ByteString deliveredId);
            if (knownDelivery && deliveredId != eventId)
            {
                return Outcome.ConflictingEventIdentity;
            }
            if (m_occurrences.TryGetValue(eventId, out EventOccurrence previous))
            {
                if (previous.EventType != occurrence.EventType || previous.SourceNode != occurrence.SourceNode)
                {
                    return Outcome.ConflictingEventIdentity;
                }
                return knownDelivery ? Outcome.DuplicateDelivery : Outcome.DuplicateOccurrence;
            }

            return m_occurrences.Count == m_identityCapacity
                ? Outcome.EventIdentityCapacityExceeded
                : Outcome.Accepted;
        }

        private EventOccurrence RecordAcceptedEvent((string Source, string Id) delivery, in EventOccurrence occurrence)
        {
            EventOccurrence snapshot = CopyEventId(occurrence);
            m_eventDeliveries.Add(delivery, snapshot.Identity.EventId);
            m_occurrences.Add(snapshot.Identity.EventId, snapshot);

            // The input and the returned receipt must not alias an identity dictionary key.
            return CopyEventId(snapshot);
        }

        private static EventOccurrence CopyEventId(in EventOccurrence occurrence)
        {
            return occurrence with
            {
                Identity = occurrence.Identity with { EventId = occurrence.Identity.EventId.Copy() }
            };
        }

        /// <summary>
        /// Exact identity domain already verified by admission. Authority names the effective local host
        /// or preserved upstream source owner, never the CloudEvents delivery source or notifier.
        /// </summary>
        internal readonly record struct OccurrenceDomain(EventIdentityMode Mode, string Authority);

        /// <summary>
        /// Occurrence identity in the admitted host/source domain, independent of delivery and sequence.
        /// </summary>
        internal readonly record struct OccurrenceIdentity(OccurrenceDomain Domain, ByteString EventId);

        /// <summary>
        /// Typed evidence retained with the accepted occurrence. Node identifiers use the admitted
        /// publishing namespace context, and SourceNode can be the native null NodeId.
        /// </summary>
        internal readonly record struct EventOccurrence(
            OccurrenceIdentity Identity, NodeId EventType, NodeId SourceNode);

        /// <summary>
        /// The effective application occurrence identity mode, selected by admission, not by the message.
        /// </summary>
        internal enum EventIdentityMode
        {
            LocalReEmission = 1,
            TransparentForwarding
        }

        /// <summary>
        /// Committed identity operand positions and effective type for the admitted event form.
        /// The optional type table must be the verified, pinned deployment hierarchy.
        /// </summary>
        internal sealed class EventSelection
        {
            /// <summary>
            /// Binds the effective occurrence domain and exact native identity slots.
            /// </summary>
            internal EventSelection(
                OccurrenceDomain domain,
                NodeId eventType,
                int idOrdinal,
                int typeOrdinal,
                int sourceOrdinal,
                ITypeTable? pinnedTypeHierarchy = null)
            {
                if (string.IsNullOrEmpty(domain.Authority) ||
                    domain.Mode is not (EventIdentityMode.LocalReEmission or EventIdentityMode.TransparentForwarding))
                {
                    throw new ArgumentException(
                        "An admitted mode and occurrence authority are required.", nameof(domain));
                }
                if (eventType.IsNull)
                {
                    throw new ArgumentException("An effective event type is required.", nameof(eventType));
                }
                if (idOrdinal < 0 ||
                    typeOrdinal < 0 ||
                    sourceOrdinal < 0 ||
                    idOrdinal == typeOrdinal ||
                    idOrdinal == sourceOrdinal ||
                    typeOrdinal == sourceOrdinal)
                {
                    throw new ArgumentException(
                        "Event identity operands must occupy distinct nonnegative field slots.");
                }

                m_domain = domain;
                m_eventType = eventType;
                m_idOrdinal = idOrdinal;
                m_typeOrdinal = typeOrdinal;
                m_sourceOrdinal = sourceOrdinal;
                m_pinnedTypeHierarchy = pinnedTypeHierarchy;
            }

            /// <summary>
            /// Checks that all identity operands are in the selected native field list.
            /// </summary>
            internal bool FitsFieldCount(int fieldCount)
            {
                return m_idOrdinal < fieldCount && m_typeOrdinal < fieldCount && m_sourceOrdinal < fieldCount;
            }

            /// <summary>
            /// Reads the effective identity from one complete, native-ordered decoded event. The ledger
            /// validates membership and order before calling this method.
            /// </summary>
            internal bool TryReadOccurrence(ArrayOf<Field> fields, out EventOccurrence occurrence)
            {
                occurrence = default;
                DataValue id = fields[m_idOrdinal].Value;
                DataValue type = fields[m_typeOrdinal].Value;
                DataValue source = fields[m_sourceOrdinal].Value;
                if (!id.IsGood ||
                    !type.IsGood ||
                    !source.IsGood ||
                    id.WrappedValue.TypeInfo != TypeInfo.Scalars.ByteString ||
                    !id.WrappedValue.TryGetValue(out ByteString eventId) ||
                    eventId.IsEmpty ||
                    type.WrappedValue.TypeInfo != TypeInfo.Scalars.NodeId ||
                    !type.WrappedValue.TryGetValue(out NodeId actualType) ||
                    actualType.IsNull ||
                    (actualType != m_eventType && m_pinnedTypeHierarchy?.IsTypeOf(actualType, m_eventType) != true))
                {
                    return false;
                }

                NodeId sourceNode = NodeId.Null;
                if (!source.WrappedValue.IsNull &&
                    (source.WrappedValue.TypeInfo != TypeInfo.Scalars.NodeId ||
                        !source.WrappedValue.TryGetValue(out sourceNode)))
                {
                    return false;
                }

                occurrence = new EventOccurrence(new OccurrenceIdentity(m_domain, eventId), actualType, sourceNode);
                return true;
            }

            private readonly OccurrenceDomain m_domain;
            private readonly NodeId m_eventType;
            private readonly int m_idOrdinal;
            private readonly int m_typeOrdinal;
            private readonly int m_sourceOrdinal;
            private readonly ITypeTable? m_pinnedTypeHierarchy;
        }

        private readonly Dictionary<(string Source, string Id), ByteString> m_eventDeliveries = [];
        private readonly Dictionary<ByteString, EventOccurrence> m_occurrences = [];
    }
}
