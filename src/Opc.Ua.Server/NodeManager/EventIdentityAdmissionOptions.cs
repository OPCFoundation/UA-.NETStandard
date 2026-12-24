// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Bounds the optional server-wide event identity guarantee.
    /// </summary>
    public sealed record EventIdentityAdmissionOptions
    {
        /// <summary>
        /// Gets the maximum simultaneously tracked EventIds of native publications,
        /// including queued or retained occurrences. The evidence is reclaimable after
        /// its event targets and notification references drain. Reclamation can lag until
        /// unowned targets are collected. Exhaustion never evicts a live occurrence.
        /// </summary>
        public int MaxEventIdentities { get; init; } = 65_536;

        /// <summary>
        /// Gets the maximum simultaneously tracked EventIds of projected events, in addition
        /// to <see cref="MaxEventIdentities"/>. Each source of projected events (for example an
        /// event declaration of a WoT Thing Description) that reported an event has an equal
        /// share. A source that exceeds its share stops tracking its own oldest EventId, so it
        /// affects neither native events nor other sources. With more sources than identities the
        /// share is zero, and the EventIds of projected events are not tracked.
        /// </summary>
        public int MaxProjectedEventIdentities { get; init; } = 65_536;
    }

    /// <summary>
    /// Trusted provider evidence identifying one occurrence, independently of its
    /// EventId. Matching bytes or fields from different authorities are not evidence.
    /// </summary>
    public interface IEventIdentitySource
    {
        /// <summary>
        /// Determines whether both providers demonstrably describe the same occurrence.
        /// Admission requires agreement in both directions. Implementations must not
        /// perform I/O or call back into event publication.
        /// </summary>
        /// <param name="other">The event identity source.</param>
        bool IsSameOccurrence(IEventIdentitySource other);
    }
}
