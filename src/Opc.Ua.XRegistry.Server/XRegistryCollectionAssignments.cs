// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// The exact source authority and its assigned identifier. A retained row reserves the identifier
    /// independently of whether an entity currently exists.
    /// </summary>
    public sealed record XRegistrySourceAssignment
    {
        /// <summary>
        /// Creates a row from the original authority key and allocated identifier.
        /// </summary>
        public XRegistrySourceAssignment(string authorityKey, string identifier)
        {
            AuthorityKey = authorityKey ?? throw new ArgumentNullException(nameof(authorityKey));
            Identifier = identifier ?? throw new ArgumentNullException(nameof(identifier));
        }

        /// <summary>
        /// Gets the exact source key supplied by the domain.
        /// </summary>
        public string AuthorityKey { get; }

        /// <summary>
        /// Gets the case-preserving assigned identifier.
        /// </summary>
        public string Identifier { get; }
    }

    /// <summary>
    /// Verified retained assignments for one collection, including identifiers of deleted entries.
    /// </summary>
    public sealed class XRegistryCollectionAssignments
    {
        /// <summary>
        /// Creates evidence for a collection from its complete recovered assignment table.
        /// Supply an explicit empty array only for a verified empty table.
        /// </summary>
        public XRegistryCollectionAssignments(
            XRegistryCollectionKey collection,
            ArrayOf<XRegistrySourceAssignment> assignments)
        {
            Collection = collection ?? throw new ArgumentNullException(nameof(collection));
            if (assignments.IsNull)
            {
                throw new ArgumentException("The retained assignment table was not established.", nameof(assignments));
            }
            m_assignments = new(assignments.Count, StringComparer.Ordinal);
            // Allocated identifiers use an ASCII alphabet; ordinal casing here is only for collisions.
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (XRegistrySourceAssignment assignment in assignments)
            {
                if (assignment is null ||
                    m_assignments.ContainsKey(assignment.AuthorityKey) ||
                    !occupied.Add(assignment.Identifier))
                {
                    throw new ArgumentException("Recovered authority keys and identifiers must be unique.",
                        nameof(assignments));
                }
                _ = collection.Owner.Role == XRegistryEntityRole.Registry
                    ? XRegistryEntityKey.CreateGroup(collection, assignment.Identifier)
                    : XRegistryEntityKey.CreateResource(collection, assignment.Identifier);
                m_assignments.Add(assignment.AuthorityKey, assignment);
            }
        }

        /// <summary>
        /// Gets the owning collection.
        /// </summary>
        public XRegistryCollectionKey Collection { get; }

        /// <summary>
        /// Gets the retained rows, including reservations for deleted entities.
        /// </summary>
        public ArrayOf<XRegistrySourceAssignment> Assignments => [.. m_assignments.Values];

        /// <summary>
        /// Gets the identifier already reserved for the exact key, or null if it has no assignment.
        /// </summary>
        public string? FindIdentifier(string authorityKey)
        {
            return m_assignments.TryGetValue(authorityKey, out XRegistrySourceAssignment? assigned)
                ? assigned.Identifier
                : null;
        }

        /// <summary>
        /// Selects a candidate only for an unassigned authority. Source identity is not lookup identity.
        /// </summary>
        internal string AllocateIdentifier(string sourceIdentity, string prefix)
        {
            string[] occupied = [.. m_assignments.Values.Select(static row => row.Identifier)];
            return XRegistryIdentifier.FromSourceIdentity(sourceIdentity, new ArrayOf<string>(occupied), prefix);
        }

        /// <summary>
        /// Returns a replacement table without mutating the selected committed checkpoint.
        /// </summary>
        internal XRegistryCollectionAssignments Add(string key, string identifier)
        {
            return new(Collection, [.. Assignments.Span, new(key, identifier)]);
        }

        /// <summary>
        /// Checks exact authority-to-identifier evidence, independently of enumeration order.
        /// </summary>
        internal bool Matches(XRegistryCollectionAssignments other)
        {
            return m_assignments.Count == other.m_assignments.Count &&
                m_assignments.Values.All(row => string.Equals(
                    other.FindIdentifier(row.AuthorityKey), row.Identifier, StringComparison.Ordinal));
        }

        private readonly Dictionary<string, XRegistrySourceAssignment> m_assignments;
    }
}
