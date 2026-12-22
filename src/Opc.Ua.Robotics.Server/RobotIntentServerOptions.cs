// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Robotics.Server
{
    /// <summary>
    /// Options for the standalone Robot Intent node manager.
    /// </summary>
    public sealed class RobotIntentServerOptions
    {
        /// <summary>
        /// Gets or sets the application-owned namespace used for instances.
        /// </summary>
        public string InstanceNamespaceUri { get; set; } = "urn:opcfoundation:robot-intent:instances";

        /// <summary>
        /// Validates the option values.
        /// </summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(InstanceNamespaceUri))
            {
                throw new ArgumentException(
                    "A non-empty Robot Intent instance namespace URI is required.",
                    nameof(InstanceNamespaceUri));
            }
        }
    }
}
