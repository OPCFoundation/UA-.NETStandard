// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Counts bodies across a single delivery and detects captures hidden from generated visitors.
    /// </summary>
    internal sealed class CapturedBodyBudget
    {
        /// <summary>
        /// Sets the aggregate limit for the entire logical delivery.
        /// </summary>
        internal CapturedBodyBudget(int maximum, int batchSize = 1)
        {
            m_maximum = maximum;
            BeginReplayGroup(batchSize);
        }

        /// <summary>
        /// Whether multiple matching binary bodies are being replayed for this delivery.
        /// </summary>
        internal bool IsBatch { get; private set; }

        /// <summary>
        /// A pristine context for this batch, never passed to a codec.
        /// </summary>
        internal ServiceMessageContext? ReplayTemplate { get; set; }

        /// <summary>
        /// Start a new factory image's batch without resetting the delivery's nested body counts.
        /// </summary>
        internal void BeginReplayGroup(int count)
        {
            ReplayTemplate = null;
            IsBatch = count > 2;
        }

        /// <summary>
        /// Records a nested body that must be decoded inline or exposed by the next visitor pass.
        /// </summary>
        internal void RecordNestedBody()
        {
            m_pending++;
        }

        /// <summary>
        /// Counts an element consumed directly by a typed-only matrix field.
        /// </summary>
        internal void ConsumeInline()
        {
            if (m_pending > 0)
            {
                m_pending--;
            }
            Charge();
        }

        /// <summary>
        /// Charges a body once, whether reached through an inline field or a visitor.
        /// </summary>
        internal void Charge()
        {
            if (++m_charged > m_maximum)
            {
                throw LimitExceeded();
            }
        }

        /// <summary>
        /// Ensures an inherited or handwritten field did not hide part of this delivery.
        /// </summary>
        internal void CompleteInspection(int exposed)
        {
            if (exposed < m_pending)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The codec did not expose all captured fields. Regenerate the type and its base visitors.");
            }
            m_pending = 0;
        }

        private static ServiceResultException LimitExceeded()
        {
            return new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                "Too many opaque bodies in this delivery.");
        }

        private readonly int m_maximum;
        private int m_pending;
        private int m_charged;
    }

    /// <summary>
    /// Per-message decisions for opaque application values. The policy owns the origin
    /// mapping snapshot, not the decoder or the session that received the message.
    /// </summary>
    internal interface IExtensionObjectCapturePolicy
    {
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

        /// <summary>
        /// Whether the tables the body was received with have these sizes. An index beyond their
        /// end has no meaning in the body, but gets one in a message with longer tables.
        /// </summary>
        /// <param name="namespaceCount">The number of namespaces in the tables of a message.</param>
        /// <param name="serverCount">The number of servers in the tables of a message.</param>
        bool HasTableSizes(int namespaceCount, int serverCount);
    }
}
