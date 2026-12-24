// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;

namespace Opc.Ua
{
    /// <summary>
    /// Per-message decisions for opaque application values. The policy owns the origin
    /// mapping snapshot, not the decoder or the session that received the message.
    /// </summary>
    internal interface IExtensionObjectCapturePolicy
    {
        /// <summary>
        /// Tests whether a compact JSON envelope with no fields represents a known default instance.
        /// </summary>
        /// <param name="typeId">The DataType identifier on the envelope.</param>
        /// <returns>True for an already registered private codec. This probe must not start discovery.</returns>
        bool IsRegistered(ExpandedNodeId typeId);

        /// <summary>
        /// Decides whether the decoder should capture an ExtensionObject body instead of decoding it now.
        /// </summary>
        /// <param name="context">The message context with the mappings in effect after reading the type ID.</param>
        /// <param name="typeId">The DataType or encoding ID carried by the wire envelope.</param>
        /// <param name="fieldName">The containing field's wire name, or <see langword="null"/> if unnamed.</param>
        /// <param name="inVariant">Whether the body is a scalar or element inside a Variant.</param>
        /// <param name="selected">
        /// When the method returns <see langword="true"/>, the policy to attach to the captured body.
        /// It can differ from this policy if the mapping tables grew. Otherwise, <see langword="null"/>.
        /// </param>
        /// <returns>
        /// <see langword="true"/> to retain the encoded body; <see langword="false"/> to continue normal
        /// decoding, including the codec's usual handling of unknown types. Neither outcome discards the value.
        /// </returns>
        /// <exception cref="ServiceResultException">The original mappings are no longer valid.</exception>
        bool TrySelect(
            IServiceMessageContext context,
            ExpandedNodeId typeId,
            string? fieldName,
            bool inVariant,
            [NotNullWhen(true)] out IExtensionObjectCapturePolicy? selected);

        /// <summary>
        /// Checks whether the destination can forward the original body without decoding it.
        /// </summary>
        /// <param name="typeId">The identifier the writer will place on the envelope.</param>
        /// <param name="bodyEncoding">The encoding of the retained payload, not necessarily the envelope.</param>
        /// <param name="encoder">The destination writer and its namespace and server tables.</param>
        /// <exception cref="ServiceResultException">
        /// The destination cannot represent the identifier, mappings or payload encoding.
        /// </exception>
        void ValidateForwarding(
            ExpandedNodeId typeId,
            ExtensionObjectEncoding bodyEncoding,
            IEncoder encoder);
    }
}
