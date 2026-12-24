// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Opc.Ua.Client
{
    /// <summary>
    /// A session generation's non-owning response context factory and ExtensionObject capture policy.
    /// </summary>
    internal sealed class ComplexValueOrigin :
        IResponseContextFactory,
        IExtensionObjectCapturePolicy
    {
        /// <summary>
        /// Captures the decoder's tables without retaining the session or response.
        /// </summary>
        internal ComplexValueOrigin(ComplexTypeCoordinator owner, IServiceMessageContext context)
        {
            m_owner = new WeakReference<ComplexTypeCoordinator>(owner);
            m_explicit = owner.Options.Delivery == ComplexTypeDelivery.Explicit;
            m_jsonProfile = owner.JsonProfile;
            m_namespaceTable = new WeakReference<StringTable>(context.NamespaceUris);
            m_serverTable = new WeakReference<StringTable>(context.ServerUris);
            m_namespaces = context.NamespaceUris.GetSnapshot(out m_namespaceVersion);
            m_servers = context.ServerUris.GetSnapshot(out m_serverVersion);
        }

        /// <inheritdoc/>
        public void ValidateDispatch()
        {
            GetOwner();
        }

        /// <inheritdoc/>
        public IServiceMessageContext Create(IServiceMessageContext source)
        {
            return Create(source, source.Factory);
        }

        /// <summary>
        /// Uses a private type registry but keeps URI additions visible to the originating session.
        /// </summary>
        internal ServiceMessageContext Create(IServiceMessageContext source, IEncodeableFactory factory)
        {
            // Keep the transport's live tables for JSON namespace additions. Only
            // the decoder settings and policy belong to this individual response.
            return new ServiceMessageContext(source.Telemetry, factory, source.NamespaceUris, source.ServerUris)
            {
                JsonEncodingProfile = m_jsonProfile,
                MaxArrayLength = source.MaxArrayLength,
                MaxStringLength = source.MaxStringLength,
                MaxByteStringLength = source.MaxByteStringLength,
                MaxMessageSize = source.MaxMessageSize,
                MaxDecoderRecoveries = source.MaxDecoderRecoveries,
                MaxEncodingNestingLevels = source.MaxEncodingNestingLevels,
                DeferNotificationBodies = source is ServiceMessageContext { DeferNotificationBodies: true },
                RecycleNotificationBodies = source is ServiceMessageContext { RecycleNotificationBodies: true },
                ExtensionObjectCapturePolicy = this
            };
        }

        /// <inheritdoc/>
        public bool IsRegistered(ExpandedNodeId typeId)
        {
            return m_owner.TryGetTarget(out ComplexTypeCoordinator? owner) && owner.IsRegistered(typeId);
        }

        /// <inheritdoc/>
        public bool TrySelect(
            IServiceMessageContext context,
            ExpandedNodeId typeId,
            string? fieldName,
            bool inVariant,
            [NotNullWhen(true)] out IExtensionObjectCapturePolicy? selected)
        {
            selected = null;
            if (typeId.IsNull)
            {
                return false;
            }
            // NotificationData and HistoryData are protocol containers even with a vendor
            // encoding. An AdditionalParameters header carries stack control information.
            bool applicationHeader = fieldName == "AdditionalHeader" && typeId != s_parameters.TypeId &&
                typeId != s_parameters.BinaryEncodingId && typeId != s_parameters.XmlEncodingId;
            if (!(inVariant || fieldName == "FilterResult" || applicationHeader ||
                context is ServiceMessageContext { IsRetainedDecode: true }) ||
                (!m_explicit && context.Factory.TryGetEncodeableType(typeId, out _)))
            {
                return false;
            }
            // JSON can append a namespace while reading the identifier itself.
            // Older envelopes must keep exactly the prefix they were decoded with.
            ComplexValueOrigin latest = Volatile.Read(ref m_latest) ?? this;
            if (latest.m_namespaces.Count == context.NamespaceUris.Count &&
                latest.m_servers.Count == context.ServerUris.Count && latest.Matches(context))
            {
                selected = latest;
                return true;
            }
            if (!Matches(context) || !m_owner.TryGetTarget(out ComplexTypeCoordinator? owner))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, "The response mapping changed.");
            }
            var snapshot = new ComplexValueOrigin(owner, context);
            Volatile.Write(ref m_latest, snapshot);
            selected = snapshot;
            return true;
        }

        /// <inheritdoc/>
        public void ValidateForwarding(
            ExpandedNodeId typeId,
            ExtensionObjectEncoding bodyEncoding,
            IEncoder encoder)
        {
            ValidateDestination(typeId, bodyEncoding, encoder.EncodingType, encoder.Context);
            if (encoder is JsonEncoder json)
            {
                ValidateJsonProfile(json.Options);
            }
        }

        /// <summary>
        /// Checks the wire shape, including enum, optional-field and union discriminators.
        /// </summary>
        internal void ValidateJsonProfile(JsonEncoderOptions? target)
        {
            if (m_jsonProfile != null && target != null && m_jsonProfile != target)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "Resolve the captured value before changing its JSON encoding profile.");
            }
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
        /// Checks the actual tables used for decoding, including URIs first seen inside a JSON body.
        /// </summary>
        internal static void ValidateMappings(IServiceMessageContext source, IServiceMessageContext destination)
        {
            if ((!ReferenceEquals(source.NamespaceUris, destination.NamespaceUris) &&
                !Matches(destination.NamespaceUris, source.NamespaceUris.ToArrayOf())) ||
                (!ReferenceEquals(source.ServerUris, destination.ServerUris) &&
                !Matches(destination.ServerUris, source.ServerUris.ToArrayOf())))
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "Resolve the captured value and map its identifiers before sending it to another session.");
            }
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
            return Matches(table, captured);
        }

        /// <summary>
        /// Checks that every captured index still identifies the same URI.
        /// </summary>
        internal static bool Matches(StringTable table, ArrayOf<string> captured)
        {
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
        private readonly JsonEncoderOptions? m_jsonProfile;
        private ComplexValueOrigin? m_latest;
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
