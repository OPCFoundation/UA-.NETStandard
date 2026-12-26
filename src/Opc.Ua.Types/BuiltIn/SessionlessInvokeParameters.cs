// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// The parameters of a SessionlessInvoke envelope that apply to the Service request
    /// it carries (OPC 10000-4 §6.3.2). They are untrusted input.
    /// </summary>
    /// <remarks>
    /// Also the <see cref="IRequestParkSink"/> of the request, see
    /// <see cref="RequestLifetime.SessionlessInvoke"/>.
    /// </remarks>
    internal sealed class SessionlessInvokeParameters : IRequestParkSink
    {
        /// <summary>
        /// Creates the parameters.
        /// </summary>
        /// <param name="urisVersion">The urisVersion of the envelope.</param>
        /// <param name="localeIds">The localeIds of the envelope.</param>
        public SessionlessInvokeParameters(uint urisVersion, ArrayOf<string?> localeIds)
        {
            UrisVersion = urisVersion;
            LocaleIds = localeIds;
        }

        /// <summary>
        /// The version of the NamespaceArray and ServerArray the indexes in the request
        /// refer to, or 0 when the envelope listed the URIs instead.
        /// </summary>
        public uint UrisVersion { get; }

        /// <summary>
        /// The locales for the response, most preferred first.
        /// </summary>
        public ArrayOf<string?> LocaleIds { get; }

        /// <summary>
        /// The sink of the request, or <c>null</c> if it does not park.
        /// </summary>
        public IRequestParkSink? ParkSink { get; set; }

        /// <inheritdoc/>
        public void NotifyParked()
        {
            ParkSink?.NotifyParked();
        }
    }
}
