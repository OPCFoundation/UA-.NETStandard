// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Encoding.Json;
using Opc.Ua.PubSub.Mqtt;
using PubSubJsonDataSetMessage = Opc.Ua.PubSub.Encoding.Json.JsonDataSetMessage;
using PubSubJsonEncoder = Opc.Ua.PubSub.Encoding.Json.JsonEncoder;
using PubSubJsonNetworkMessage = Opc.Ua.PubSub.Encoding.Json.JsonNetworkMessage;

namespace Opc.Ua.OpenUsd.Server.PubSub
{
    /// <summary>
    /// Wire settings for a previously admitted OpenUSD JSON-Minimal cyclic publication.
    /// The Descriptor already identifies its Thing, affordance and native writer.
    /// </summary>
    /// <param name="Topic">Configured MQTT publish topic.</param>
    /// <param name="Qos">Admitted MQTT delivery quality.</param>
    /// <param name="Source">Exact configured CloudEvents source URI-reference.</param>
    /// <param name="SemanticType">Authored or derived semantic CloudEvents type.</param>
    /// <param name="DescriptorUrl">Configured Descriptor URL.</param>
    /// <param name="MessageSchema">Exact identifier of the admitted payload schema.</param>
    /// <param name="PublisherId">Admitted native publisher identity, including its type.</param>
    /// <param name="DataSetWriterId">Numeric native writer identity of the selected form.</param>
    /// <param name="Subject">Optional CloudEvents subject supplied by configuration.</param>
    internal sealed record OpenUsdMinimalDataSetPublication(
        string Topic,
        MqttQualityOfService Qos,
        string Source,
        string SemanticType,
        string DescriptorUrl,
        string MessageSchema,
        PublisherId PublisherId,
        ushort DataSetWriterId,
        string? Subject = null)
    {
        /// <summary>
        /// Encodes one already admitted keyframe as a binary CloudEvent for MQTT 5.
        /// The caller admits the payload alternatives and assigns the logical message ID before delivery.
        /// Redelivery uses the same ID.
        /// </summary>
        internal async ValueTask<MqttMessage> EncodeAsync(
            MqttProtocolVersion protocolVersion,
            string messageId,
            PubSubJsonDataSetMessage frame,
            PubSubNetworkMessageContext context,
            CancellationToken cancellationToken = default)
        {
            if (frame is null)
            {
                throw new ArgumentNullException(nameof(frame));
            }
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            cancellationToken.ThrowIfCancellationRequested();
            ValidateContext(protocolVersion, messageId);
            if (!HasPublisherIdentity(PublisherId) ||
                DataSetWriterId is 0 or > 32767 ||
                frame.PublisherId != PublisherId ||
                frame.DataSetWriterId != DataSetWriterId)
            {
                throw new ArgumentException("The frame must match the selected typed publisher and writer.",
                    nameof(frame));
            }
            if (frame.MessageType != PubSubDataSetMessageType.KeyFrame ||
                (!string.IsNullOrEmpty(frame.MessageTypeName) &&
                    frame.MessageTypeName != JsonDataSetMessageType.KeyFrame) ||
                frame.Fields.IsEmpty)
            {
                throw new ArgumentException("Only a nonempty JSON-Minimal keyframe is supported.", nameof(frame));
            }
            uint status = frame.Status.Code;
            if (status > int.MaxValue)
            {
                throw new InvalidOperationException("The native message status does not fit a CloudEvents Integer.");
            }

            // With both header bits clear, Part 14 writes the fields directly into the single object.
            var message = new PubSubJsonNetworkMessage
            {
                ContentMask = JsonNetworkMessageContentMask.SingleDataSetMessage,
                DataSetMessages =
                [
                    frame with
                    {
                        ContentMask = JsonDataSetMessageContentMask.FieldEncoding2,
                        FieldContentMask = DataSetFieldContentMask.RawData,
                        Fields = PrepareFields(frame)
                    }
                ]
            };
            ReadOnlyMemory<byte> payload = await s_encoder.EncodeAsync(message, context, cancellationToken)
                .ConfigureAwait(false);
            var properties = new List<KeyValuePair<string, string>>(11)
            {
                new("specversion", "1.0"),
                new("id", messageId),
                new("source", Source),
                new("type", SemanticType),
                new("describedby", DescriptorUrl),
                new("dataschema", MessageSchema),
                new("opcuamessagetype", JsonDataSetMessageType.KeyFrame),
                new("opcuasequence", frame.SequenceNumber.ToString(CultureInfo.InvariantCulture))
            };
            if (Subject is not null)
            {
                properties.Add(new("subject", Subject));
            }
            if (status != 0)
            {
                properties.Add(new("opcuastatus", status.ToString(CultureInfo.InvariantCulture)));
            }
            if (!frame.Timestamp.IsNull)
            {
                properties.Add(new("time",
                    frame.Timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)));
            }

            return new MqttMessage(Topic, payload, Qos, Retain: false, ContentType: MqttEncoding.Json.ToContentType(),
                ResponseTopic: null, UserProperties: properties.AsReadOnly());
        }

        private void ValidateContext(MqttProtocolVersion protocolVersion, string messageId)
        {
            if (protocolVersion != MqttProtocolVersion.V500)
            {
                throw new NotSupportedException("JSON-Minimal CloudEvents require MQTT 5.");
            }
            if (!IsMqttString(Topic) ||
                Topic.AsSpan().IndexOfAny('+', '#') >= 0 ||
                Qos is < MqttQualityOfService.AtMostOnce or > MqttQualityOfService.ExactlyOnce)
            {
                throw new ArgumentException("The selected form must supply a concrete MQTT topic and valid QoS.");
            }
            if (!IsMqttString(messageId))
            {
                throw new ArgumentException("An authored CloudEvents message ID is required.", nameof(messageId));
            }
            if (!IsMqttString(Source) ||
                !Uri.IsWellFormedUriString(Source, UriKind.RelativeOrAbsolute) ||
                !IsMqttString(SemanticType) ||
                !IsSemanticType(SemanticType) ||
                !IsMqttString(DescriptorUrl) ||
                !IsDescriptorUrl(DescriptorUrl) ||
                !IsMqttString(MessageSchema) ||
                !Uri.IsWellFormedUriString(MessageSchema, UriKind.Absolute) ||
                (Subject is not null && !IsMqttString(Subject)))
            {
                throw new ArgumentException("The selected publication has invalid CloudEvents context.");
            }
        }

        private static ArrayOf<DataSetField> PrepareFields(PubSubJsonDataSetMessage frame)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            ReadOnlySpan<DataSetField> fields = frame.Fields.Span;
            DataSetField[]? prepared = null;
            for (int i = 0; i < fields.Length; i++)
            {
                DataSetField field = fields[i];
                if (field is null ||
                    field.Encoding != PubSubFieldEncoding.RawData ||
                    string.IsNullOrEmpty(field.Name) ||
                    !names.Add(field.Name))
                {
                    throw new ArgumentException("JSON-Minimal requires uniquely named RawData fields.", nameof(frame));
                }
                _ = s_utf8.GetByteCount(field.Name);
                if (StatusCode.IsBad(field.StatusCode))
                {
                    prepared ??= fields.ToArray();
                    prepared[i] = field with { Value = Variant.From(field.StatusCode) };
                }
                else if (StatusCode.IsUncertain(field.StatusCode) && !StatusCode.IsUncertain(frame.Status))
                {
                    throw new InvalidOperationException(
                        "An Uncertain RawData field requires Uncertain message status.");
                }
            }
            return prepared is null ? frame.Fields : new ArrayOf<DataSetField>(prepared);
        }

        private static bool HasPublisherIdentity(PublisherId publisherId)
        {
            return publisherId.Type switch
            {
                PublisherIdType.Byte => publisherId.TryGetByte(out byte value) && value != 0,
                PublisherIdType.UInt16 => publisherId.TryGetUInt16(out ushort value) && value != 0,
                PublisherIdType.UInt32 => publisherId.TryGetUInt32(out uint value) && value != 0,
                PublisherIdType.UInt64 => publisherId.TryGetUInt64(out ulong value) && value != 0,
                PublisherIdType.String => publisherId.TryGetString(out string? value) && !string.IsNullOrEmpty(value),
                _ => false
            };
        }

        private static bool IsSemanticType(string value)
        {
            int revision = value.AsSpan().LastIndexOf('.');
            if (revision < 1 ||
                revision + 2 >= value.Length ||
                value[revision + 1] != 'v' ||
                value[revision + 2] is < '1' or > '9')
            {
                return false;
            }
            for (int i = revision + 3; i < value.Length; i++)
            {
                if (value[i] is < '0' or > '9')
                {
                    return false;
                }
            }
            bool segmentStart = true;
            for (int i = 0; i < revision; i++)
            {
                char character = value[i];
                if (character is '_' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') ||
                    (!segmentStart && character is >= '0' and <= '9'))
                {
                    segmentStart = false;
                }
                else if (!segmentStart && character == '.')
                {
                    segmentStart = true;
                }
                else
                {
                    return false;
                }
            }
            return !segmentStart;
        }

        private static bool IsDescriptorUrl(string value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out Uri? descriptor) &&
                descriptor.IsWellFormedOriginalString() &&
                descriptor.Scheme is "http" or "https" &&
                !value.Contains('#', StringComparison.Ordinal);
        }

        private static bool IsMqttString(string value)
        {
            if (string.IsNullOrEmpty(value) || s_utf8.GetByteCount(value) > ushort.MaxValue)
            {
                return false;
            }
            for (int i = 0; i < value.Length; i++)
            {
                int scalar = value[i];
                if (char.IsHighSurrogate(value[i]))
                {
                    scalar = char.ConvertToUtf32(value, i);
                    i++;
                }
                if (scalar is <= 0x1F or (>= 0x7F and <= 0x9F) or (>= 0xFDD0 and <= 0xFDEF) ||
                    (scalar & 0xFFFF) >= 0xFFFE)
                {
                    return false;
                }
            }
            return true;
        }

        private static readonly PubSubJsonEncoder s_encoder = new(JsonEncodingMode.Verbose);
        private static readonly UTF8Encoding s_utf8 = new(false, true);
    }
}
