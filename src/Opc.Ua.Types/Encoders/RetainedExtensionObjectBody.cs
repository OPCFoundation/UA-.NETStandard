// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// An owned wire body, never a decoded instance. Keep only the decoder state needed
    /// for a later conversion, not its message buffer, factory or mutable context.
    /// </summary>
    internal sealed class RetainedExtensionObjectBody
    {
        /// <summary>
        /// Captures the original envelope and the limits in effect at its position.
        /// Decoder mapping arrays are replaced, never modified, by SetMappingTables.
        /// </summary>
        internal RetainedExtensionObjectBody(
            ExtensionObject raw,
            IRetainedBodyPolicy policy,
            IDecoder? decoder = null,
            uint nestingLevel = 0,
            ushort[]? namespaceMappings = null,
            ushort[]? serverMappings = null,
            DecoderRecoveries? recoveries = null,
            JsonDecoderOptions? jsonOptions = null,
            XmlDecoderOptions? xmlOptions = null)
        {
            Raw = raw;
            Policy = policy;
            EnvelopeEncoding = decoder?.EncodingType;
            NestingLevel = nestingLevel;
            NamespaceMappings = namespaceMappings;
            ServerMappings = serverMappings;
            Recoveries = recoveries;
            JsonOptions = jsonOptions is null ? null : jsonOptions with { };
            XmlOptions = xmlOptions ?? XmlDecoderOptions.Default;
            if (decoder != null)
            {
                IServiceMessageContext context = decoder.Context;
                m_maxStringLength = context.MaxStringLength;
                m_maxArrayLength = context.MaxArrayLength;
                m_maxByteStringLength = context.MaxByteStringLength;
                m_maxMessageSize = context.MaxMessageSize;
                m_maxNesting = context.MaxEncodingNestingLevels;
                m_maxRecoveries = context.MaxDecoderRecoveries;
                CheckSize(context);
            }
        }

        /// <summary>
        /// Original identifier and payload. The payload is never a rental.
        /// </summary>
        internal ExtensionObject Raw { get; }

        /// <summary>
        /// The origin that may resolve or forward the value.
        /// </summary>
        internal IRetainedBodyPolicy Policy { get; }

        /// <summary>
        /// JSON carries a DataType id even when UaBody contains binary or XML.
        /// </summary>
        internal EncodingType? EnvelopeEncoding { get; }

        /// <summary>
        /// Nesting outside this body.
        /// </summary>
        internal uint NestingLevel { get; }

        /// <summary>
        /// The wire to context namespace mapping.
        /// </summary>
        internal ushort[]? NamespaceMappings { get; }

        /// <summary>
        /// The wire to context server mapping.
        /// </summary>
        internal ushort[]? ServerMappings { get; }

        /// <summary>
        /// Shared work and recovery budget of the message.
        /// </summary>
        internal DecoderRecoveries? Recoveries { get; }

        /// <summary>
        /// Parsing options for an original JSON body.
        /// </summary>
        internal JsonDecoderOptions? JsonOptions { get; }

        /// <summary>
        /// Parsing options for an original XML body.
        /// </summary>
        internal XmlDecoderOptions XmlOptions { get; }

        /// <summary>
        /// Consults only this decoder's context. A typed-only field has no raw slot;
        /// only the conversion itself may read such a selected field as an instance.
        /// </summary>
        internal static IRetainedBodyPolicy? SelectPolicy(
            IDecoder decoder,
            ExpandedNodeId typeId,
            string? fieldName,
            bool inVariant,
            bool typed = false)
        {
            if (decoder.Context is not ServiceMessageContext { RetainedBodyPolicy: { } policy } context ||
                (typed && context.IsRetainedDecode) ||
                policy.Select(context, typeId, fieldName, inVariant) is not { } selected)
            {
                return null;
            }
            if (typed || typeId.IsNull)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "Cannot retain an ExtensionObject without its identifier and an opaque body slot.");
            }
            return selected;
        }

        /// <summary>
        /// Uses the caller's verified factory and origin tables, without relaxing the
        /// limits that applied to this body or changing the caller's context.
        /// </summary>
        internal ServiceMessageContext CreateDecodeContext(IServiceMessageContext context)
        {
            var result = new ServiceMessageContext(context.Telemetry, context.Factory)
            {
                NamespaceUris = context.NamespaceUris,
                ServerUris = context.ServerUris,
                MaxStringLength = SmallerLimit(m_maxStringLength, context.MaxStringLength),
                MaxArrayLength = SmallerLimit(m_maxArrayLength, context.MaxArrayLength),
                MaxByteStringLength = SmallerLimit(m_maxByteStringLength, context.MaxByteStringLength),
                MaxMessageSize = SmallerLimit(m_maxMessageSize, context.MaxMessageSize),
                MaxEncodingNestingLevels = Math.Min(m_maxNesting, context.MaxEncodingNestingLevels),
                MaxDecoderRecoveries = Math.Min(m_maxRecoveries, context.MaxDecoderRecoveries),
                RetainedBodyPolicy = Policy,
                IsRetainedDecode = true
            };
            CheckSize(result);
            return result;
        }

        /// <summary>
        /// The policy checks session mappings. Also check any codec-local mapping:
        /// rewriting the outer NodeId would not rewrite indexes inside opaque bytes.
        /// </summary>
        internal void ValidateForwarding(
            ExpandedNodeId typeId,
            IEncoder encoder,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings)
        {
            Policy.ValidateForwarding(typeId, Raw.Encoding, encoder);
            ValidateDestination(typeId, encoder.Context);
            if ((EnvelopeEncoding == EncodingType.Xml && encoder.EncodingType == EncodingType.Binary) ||
                (EnvelopeEncoding == EncodingType.Json || Raw.Encoding == ExtensionObjectEncoding.Json) !=
                    (encoder.EncodingType == EncodingType.Json) ||
                HasRemapping(namespaceMappings) || HasRemapping(serverMappings))
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingError,
                    "An opaque ExtensionObject cannot be relabeled or rebased.");
            }
        }

        /// <summary>
        /// Performs the checks that can be completed before the first wire batch.
        /// </summary>
        internal void ValidateDestination(ExpandedNodeId typeId, IServiceMessageContext context)
        {
            if (Raw.TypeId != typeId || HasRemapping(NamespaceMappings) || HasRemapping(ServerMappings))
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "An opaque ExtensionObject cannot be relabeled or rebased.");
            }
            CheckSize(context);
        }

        private static bool HasRemapping(ushort[]? mappings)
        {
            if (mappings != null)
            {
                for (int i = 0; i < mappings.Length; i++)
                {
                    if (mappings[i] != i)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private void CheckSize(IServiceMessageContext context)
        {
            int length;
            if (Raw.TryGetAsBinary(out ByteString binary))
            {
                length = binary.Length;
                if (context.MaxByteStringLength > 0 && length > context.MaxByteStringLength)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadEncodingLimitsExceeded, "Retained body exceeds MaxByteStringLength.");
                }
            }
            else if (Raw.TryGetAsXml(out XmlElement xml))
            {
                length = Encoding.UTF8.GetByteCount(xml.OuterXml ?? string.Empty);
            }
            else
            {
                length = Raw.TryGetAsJson(out string? json) ? Encoding.UTF8.GetByteCount(json) : 0;
            }
            if (context.MaxMessageSize > 0 && length > context.MaxMessageSize)
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingLimitsExceeded, "Retained body exceeds MaxMessageSize.");
            }
        }

        private static int SmallerLimit(int original, int current)
        {
            return original <= 0 ? current : current <= 0 ? original : Math.Min(original, current);
        }

        private readonly int m_maxStringLength;
        private readonly int m_maxArrayLength;
        private readonly int m_maxByteStringLength;
        private readonly int m_maxMessageSize;
        private readonly int m_maxNesting = int.MaxValue;
        private readonly int m_maxRecoveries = int.MaxValue;
    }
}
