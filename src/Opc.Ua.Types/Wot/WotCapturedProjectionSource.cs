// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// Already acquired source bytes and trusted revision facts for captured composition.
    /// </summary>
    public sealed class WotCapturedProjectionSource
    {
        /// <summary>
        /// Associates bytes with the original location, selected capture, and authenticated publication.
        /// </summary>
        /// <remarks>
        /// The caller establishes the source location and authorization before supplying the bytes.
        /// </remarks>
        public WotCapturedProjectionSource(
            string location, WotCapturedThingPin captured, WotCapturedThingPin supplied, WotResolverResult acquired)
        {
            Location = location ?? throw new ArgumentNullException(nameof(location));
            Captured = captured ?? throw new ArgumentNullException(nameof(captured));
            Supplied = supplied ?? throw new ArgumentNullException(nameof(supplied));
            Acquired = acquired ?? throw new ArgumentNullException(nameof(acquired));
        }

        /// <summary>
        /// Gets the original absolute document location from the capture owner.
        /// </summary>
        public string Location { get; }

        /// <summary>
        /// Gets the pin for the selected capture.
        /// </summary>
        public WotCapturedThingPin Captured { get; }

        /// <summary>
        /// Gets the authenticated publication facts for the acquired bytes.
        /// </summary>
        public WotCapturedThingPin Supplied { get; }

        /// <summary>
        /// Gets the source result already acquired by the caller.
        /// </summary>
        public WotResolverResult Acquired { get; }

        /// <summary>
        /// Gets a value indicating whether the caller rejects a captured SemVer prerelease.
        /// </summary>
        public bool RejectSemVerPrerelease { get; init; }

        /// <summary>
        /// Gets the caller's separate authorization for replaying this exact retained revision.
        /// </summary>
        public bool AuthorizeRetainedPinVerification { get; init; }
    }
}
