// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Implemented by a server that accepts Service requests in a SessionlessInvoke envelope
    /// (OPC 10000-4 §6.3). Every other server answers one with Bad_ServiceUnsupported.
    /// </summary>
    internal interface ISessionlessInvokeServer
    {
        /// <summary>
        /// Checks that the server accepts an envelope from the channel. It runs before the
        /// Service in the envelope, which checks the caller as for a request without one.
        /// </summary>
        /// <param name="secureChannelContext">The channel the envelope arrived on.</param>
        /// <exception cref="ServiceResultException">Bad_ServiceUnsupported if Session-less
        /// invocation is not enabled, or Bad_SecurityModeInsufficient if the channel does not
        /// encrypt.</exception>
        void ValidateSessionlessInvoke(SecureChannelContext secureChannelContext);
    }
}
