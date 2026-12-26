// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// The one definition of how a <see cref="MessageSecurityMode"/> and a security
    /// policy have to fit together, shared by the client, the channels and the server.
    /// </summary>
    internal static class MessageSecurityRules
    {
        /// <summary>
        /// Whether the policy is <see cref="SecurityPolicies.None"/>, by URI or short
        /// name. A missing policy protects nothing either and counts as None.
        /// </summary>
        public static bool IsNonePolicy(string? securityPolicyUri)
        {
            return string.IsNullOrEmpty(securityPolicyUri) ||
                SecurityPolicies.Default.GetInfo(securityPolicyUri!)?.Uri == SecurityPolicies.None;
        }

        /// <summary>
        /// Whether the mode asks for message security that the policy cannot provide:
        /// any mode other than None combined with the policy None.
        /// </summary>
        public static bool IsMismatch(MessageSecurityMode securityMode, string? securityPolicyUri)
        {
            return securityMode != MessageSecurityMode.None && IsNonePolicy(securityPolicyUri);
        }

        /// <summary>
        /// Whether messages are encrypted by the SecureChannel itself. TLS below the
        /// SecureChannel is not message security and is deliberately not considered.
        /// </summary>
        public static bool ProvidesConfidentiality(
            MessageSecurityMode securityMode,
            string? securityPolicyUri)
        {
            return securityMode == MessageSecurityMode.SignAndEncrypt &&
                !IsNonePolicy(securityPolicyUri);
        }

        /// <summary>
        /// Rejects an endpoint for which <see cref="IsMismatch"/> is <c>true</c>.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public static void ThrowIfMismatch(MessageSecurityMode securityMode, string? securityPolicyUri)
        {
            if (IsMismatch(securityMode, securityPolicyUri))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The security mode {0} requires a security policy other than None.",
                    securityMode);
            }
        }
    }
}
