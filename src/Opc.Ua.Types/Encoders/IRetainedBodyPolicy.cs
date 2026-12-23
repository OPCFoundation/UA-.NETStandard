// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Per-message decisions for opaque application values. The policy owns the origin
    /// mapping snapshot, not the decoder or the session that received the message.
    /// </summary>
    internal interface IRetainedBodyPolicy
    {
        /// <summary>
        /// Selects the origin at this field, or null to continue ordinary decoding.
        /// </summary>
        IRetainedBodyPolicy? Select(
            IServiceMessageContext context, ExpandedNodeId typeId, string? fieldName, bool inVariant);

        /// <summary>
        /// Rejects a destination whose mapping or profile cannot carry the original body.
        /// </summary>
        void ValidateForwarding(ExpandedNodeId typeId, ExtensionObjectEncoding bodyEncoding, IEncoder encoder);
    }
}
