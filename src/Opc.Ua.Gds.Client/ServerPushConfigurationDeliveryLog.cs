// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Gds.Client
{
    /// <summary>
    /// Records local conversion failures separately from a rejected server operation.
    /// </summary>
    internal static partial class ServerPushConfigurationDeliveryLog
    {
        /// <summary>
        /// Reports a local header failure separately from the received configuration method result.
        /// </summary>
        [LoggerMessage(
            EventId = GdsClientCommonEventIds.ServerPushConfigurationDelivery,
            Level = LogLevel.Warning,
            Message = "Using the received ConfigurationFile method result after local header delivery failed.")]
        public static partial void ConfigurationFileHeaderDeliveryFailed(this ILogger logger, Exception exception);
    }
}
