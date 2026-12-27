// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Client.WebApi
{
    /// <summary>
    /// The form of the requests a client sends over an <c>opcua+openapi</c> WebSocket.
    /// </summary>
    public enum WebApiWssMessageFormat
    {
        /// <summary>
        /// The JSON message of OPC 10000-6 §5.4.9: the request with a <c>UaTypeId</c>.
        /// </summary>
        JsonMessage = 0,

        /// <summary>
        /// The envelope of OPC 10000-6 G.3: the <c>ServiceId</c> and the <c>LocaleIds</c>, with
        /// the request in the <c>Body</c>.
        /// </summary>
        OpenApiEnvelope = 1
    }
}
