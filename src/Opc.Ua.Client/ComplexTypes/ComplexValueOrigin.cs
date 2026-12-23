// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Non-owning provenance shared by the opaque envelopes of one response.
    /// </summary>
    internal sealed class ComplexValueOrigin : IRetainedBodyPolicy
    {
        /// <summary>
        /// Captures the decoder's tables without retaining the session or response.
        /// </summary>
        internal ComplexValueOrigin(ComplexTypeCoordinator owner, IServiceMessageContext context)
        {
            m_owner = new WeakReference<ComplexTypeCoordinator>(owner);
            m_explicit = owner.Options.Delivery == ComplexTypeDelivery.Explicit;
            m_namespaceTable = new WeakReference<StringTable>(context.NamespaceUris);
            m_serverTable = new WeakReference<StringTable>(context.ServerUris);
            m_namespaces = context.NamespaceUris.GetSnapshot(out m_namespaceVersion);
            m_servers = context.ServerUris.GetSnapshot(out m_serverVersion);
        }

        /// <inheritdoc/>
        public IRetainedBodyPolicy? Select(
            IServiceMessageContext context, ExpandedNodeId typeId, string? fieldName, bool inVariant)
        {
            if (typeId.IsNull)
            {
                return null;
            }
            // NotificationData and HistoryData are protocol containers even with a vendor
            // encoding. An AdditionalParameters header carries stack control information.
            bool applicationHeader = fieldName == "AdditionalHeader" && typeId != s_parameters.TypeId &&
                typeId != s_parameters.BinaryEncodingId && typeId != s_parameters.XmlEncodingId;
            if (!(inVariant || fieldName == "FilterResult" || applicationHeader ||
                context is ServiceMessageContext { IsRetainedDecode: true }) ||
                (!m_explicit && context.Factory.TryGetEncodeableType(typeId, out _)))
            {
                return null;
            }
            // JSON can append a namespace while reading the identifier itself.
            // Older envelopes must keep exactly the prefix they were decoded with.
            if (m_namespaces.Count == context.NamespaceUris.Count && m_servers.Count == context.ServerUris.Count &&
                Matches(context))
            {
                return this;
            }
            if (!Matches(context) || !m_owner.TryGetTarget(out ComplexTypeCoordinator? owner))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, "The response mapping changed.");
            }
            return new ComplexValueOrigin(owner, context);
        }

        /// <inheritdoc/>
        public void ValidateForwarding(ExpandedNodeId typeId, ExtensionObjectEncoding bodyEncoding, IEncoder encoder)
        {
            ValidateDestination(typeId, bodyEncoding, encoder.EncodingType, encoder.Context);
        }

        /// <summary>
        /// Checks the outer identifier and the meaning of indexes hidden in an opaque payload.
        /// </summary>
        internal void ValidateDestination(ExpandedNodeId typeId, ExtensionObjectEncoding bodyEncoding,
            EncodingType encoding, IServiceMessageContext target)
        {
            if (!Matches(target) || ExpandedNodeId.ToNodeId(typeId, target.NamespaceUris).IsNull ||
                (bodyEncoding == ExtensionObjectEncoding.Json && encoding != EncodingType.Json))
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "The target cannot forward this representation. Resolve the value and map its identifiers first.");
            }
        }

        /// <summary>
        /// Verifies that all original indexes still mean the same thing. An append is harmless.
        /// </summary>
        internal bool Matches(IServiceMessageContext context)
        {
            return Matches(context.NamespaceUris, m_namespaceTable, m_namespaceVersion, m_namespaces) &&
                Matches(context.ServerUris, m_serverTable, m_serverVersion, m_servers);
        }

        /// <summary>
        /// Returns the originating generation, never a replacement session.
        /// </summary>
        internal ComplexTypeCoordinator GetOwner()
        {
            if (!m_owner.TryGetTarget(out ComplexTypeCoordinator? owner) || !owner.IsCurrent || !Matches(owner.Source))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, "The source generation has retired.");
            }
            return owner;
        }

        private static bool Matches(StringTable table, WeakReference<StringTable> source, long version,
            ArrayOf<string> captured)
        {
            if (source.TryGetTarget(out StringTable? original) && ReferenceEquals(table, original) &&
                table.Version == version)
            {
                return true;
            }
            if (table.Count < captured.Count)
            {
                return false;
            }
            for (int i = 0; i < captured.Count; i++)
            {
                if (!string.Equals(table.GetString((uint)i), captured[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        private readonly WeakReference<ComplexTypeCoordinator> m_owner;
        private readonly bool m_explicit;
        private readonly WeakReference<StringTable> m_namespaceTable;
        private readonly WeakReference<StringTable> m_serverTable;
        private readonly long m_namespaceVersion;
        private readonly long m_serverVersion;
        private readonly ArrayOf<string> m_namespaces;
        private readonly ArrayOf<string> m_servers;
        private static readonly AdditionalParametersType s_parameters = new();
    }
}
