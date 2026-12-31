// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Opc.Ua.WotCon.Bindings.Observability
{
    /// <summary>
    /// One immutable, already mapped OTLP JSON item. A metric contains exactly one point.
    /// The mapping layer owns signal semantics; this layer owns the request envelope.
    /// </summary>
    public sealed class WotOtlpRecord
    {
        /// <summary>
        /// Snapshots the output identity, OTLP Resource and one Metric, LogRecord or Span.
        /// </summary>
        public WotOtlpRecord(string output, WotOtlpSignal signal, JsonElement resource, JsonElement item)
        {
            if (string.IsNullOrEmpty(output))
            {
                throw new ArgumentException("An output identity is required.", nameof(output));
            }
            if (resource.ValueKind != JsonValueKind.Object || item.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Expected an OTLP resource and item.");
            }
            Output = output;
            Signal = signal;
            Resource = resource.Clone();
            Item = item.Clone();
            ValidateMembers(Resource);
            ValidateMembers(Item);
            (string resources, string scopes, string items) = signal switch
            {
                WotOtlpSignal.Metrics => ("resourceMetrics", "scopeMetrics", "metrics"),
                WotOtlpSignal.Logs => ("resourceLogs", "scopeLogs", "logRecords"),
                WotOtlpSignal.Traces => ("resourceSpans", "scopeSpans", "spans"),
                _ => throw new ArgumentOutOfRangeException(nameof(signal))
            };

            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartObject();
            writer.WriteStartArray(resources);
            writer.WriteStartObject();
            writer.WritePropertyName("resource");
            Resource.WriteTo(writer);
            writer.WriteStartArray(scopes);
            writer.WriteStartObject();
            writer.WriteStartObject("scope");
            writer.WriteString("name", "org.opcfoundation.wot.observability");
            writer.WriteString("version", "1.1");
            writer.WriteEndObject();
            writer.WriteStartArray(items);
            JsonElement value = signal == WotOtlpSignal.Metrics ? StartMetric(writer, Item) : Item;
            ValidateIdentity(Resource, value, signal);
            writer.Flush();
            m_offset = checked((int)stream.Length);
            value.WriteTo(writer);
            writer.Flush();
            m_length = checked((int)stream.Length) - m_offset;
            if (signal == WotOtlpSignal.Metrics)
            {
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            m_encoded = stream.ToArray();
        }

        /// <summary>
        /// Gets the originating output rule identity for the approval check.
        /// </summary>
        public string Output { get; }

        /// <summary>
        /// Gets the intended OTLP service.
        /// </summary>
        public WotOtlpSignal Signal { get; }

        /// <summary>
        /// Gets the resource snapshot supplied by the mapper.
        /// </summary>
        public JsonElement Resource { get; }

        /// <summary>
        /// Gets the complete item, including optional attributes, for the approval check.
        /// </summary>
        public JsonElement Item { get; }

        /// <summary>
        /// Gets the uncompressed single-record request size in bytes, including the envelope.
        /// </summary>
        public int RequestBytes => m_encoded.Length;

        /// <summary>
        /// Gets the additional bytes for the next item in a compatible batch.
        /// </summary>
        internal int AdditionalBytes => m_length + 1;

        /// <summary>
        /// Compares the exact envelope, including resource, scope, service and metric descriptor.
        /// </summary>
        internal bool CanBatchWith(WotOtlpRecord other)
        {
            return m_encoded.AsSpan(0, m_offset).SequenceEqual(other.m_encoded.AsSpan(0, other.m_offset));
        }

        /// <summary>
        /// Combines compatible items without reserializing values or duplicating the envelope.
        /// </summary>
        internal static byte[] Encode(List<WotOtlpRecord> batch)
        {
            WotOtlpRecord first = batch[0];
            if (batch.Count == 1)
            {
                return first.m_encoded;
            }
            using var stream = new MemoryStream();
            int cut = first.m_offset + first.m_length;
            stream.Write(first.m_encoded, 0, cut);
            for (int index = 1; index < batch.Count; index++)
            {
                WotOtlpRecord next = batch[index];
                stream.WriteByte((byte)',');
                stream.Write(next.m_encoded, next.m_offset, next.m_length);
            }
            stream.Write(first.m_encoded, cut, first.m_encoded.Length - cut);
            return stream.ToArray();
        }

        private static JsonElement StartMetric(Utf8JsonWriter writer, JsonElement metric)
        {
            writer.WriteStartObject();
            string? kind = null;
            foreach (JsonProperty property in metric.EnumerateObject())
            {
                if (property.Name is "gauge" or "sum" or "histogram")
                {
                    if (kind is not null || property.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw new ArgumentException("Expected exactly one metric type.", nameof(metric));
                    }
                    kind = property.Name;
                }
                else if (property.Name is "name" or "unit" or "description" or "metadata")
                {
                    property.WriteTo(writer);
                }
                else
                {
                    throw new ArgumentException("Unsupported metric member.", nameof(metric));
                }
            }
            if (kind is null ||
                !metric.TryGetProperty("name", out JsonElement name) ||
                name.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(name.GetString()) ||
                !metric.GetProperty(kind).TryGetProperty("dataPoints", out JsonElement points) ||
                points.ValueKind != JsonValueKind.Array ||
                points.GetArrayLength() != 1 ||
                points[0].ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Expected one named metric with one point.", nameof(metric));
            }
            writer.WriteStartObject(kind);
            foreach (JsonProperty property in metric.GetProperty(kind).EnumerateObject())
            {
                if (property.Name is "aggregationTemporality" or "isMonotonic")
                {
                    property.WriteTo(writer);
                }
                else if (!property.NameEquals("dataPoints"))
                {
                    throw new ArgumentException("Unsupported metric data member.", nameof(metric));
                }
            }
            writer.WriteStartArray("dataPoints");
            return points[0];
        }

        private static void ValidateIdentity(JsonElement resource, JsonElement item, WotOtlpSignal signal)
        {
            const string subjectKey = "org.opcfoundation.wot.subject";
            const string sourceKey = "org.opcfoundation.wot.source";
            Dictionary<string, JsonElement> owner = Attributes(resource);
            Dictionary<string, JsonElement> observation = Attributes(item);
            _ = Required(owner, "service.name");
            _ = Required(owner, "service.instance.id");
            string subject = Required(owner, subjectKey);
            if (!Uri.IsWellFormedUriString(subject, UriKind.Absolute) ||
                (signal == WotOtlpSignal.Metrics && Required(observation, subjectKey) != subject))
            {
                throw new ArgumentException("Invalid or inconsistent resource and metric subject.", nameof(item));
            }
            string source = Required(observation, sourceKey);
            int fragment = source.IndexOf('#', StringComparison.Ordinal);
            if (fragment < 1 ||
                fragment + 1 == source.Length ||
                source[fragment + 1] != '/' ||
                !Uri.IsWellFormedUriString(source, UriKind.Absolute))
            {
                throw new ArgumentException("Expected a source IRI with an affordance pointer.", nameof(item));
            }

            static Dictionary<string, JsonElement> Attributes(JsonElement node)
            {
                if (!node.TryGetProperty("attributes", out JsonElement attributes) ||
                    attributes.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException("Missing OTLP attributes.", nameof(node));
                }
                var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (JsonElement attribute in attributes.EnumerateArray())
                {
                    if (attribute.ValueKind != JsonValueKind.Object ||
                        !attribute.TryGetProperty("key", out JsonElement key) ||
                        key.ValueKind != JsonValueKind.String ||
                        key.GetString() is not { Length: > 0 } name ||
                        !attribute.TryGetProperty("value", out JsonElement value) ||
                        value.ValueKind != JsonValueKind.Object ||
                        result.ContainsKey(name))
                    {
                        throw new ArgumentException("Invalid or duplicate OTLP attribute.", nameof(node));
                    }
                    result.Add(name, value);
                }
                return result;
            }

            static string Required(Dictionary<string, JsonElement> fields, string key)
            {
                if (!fields.TryGetValue(key, out JsonElement value) ||
                    !value.TryGetProperty("stringValue", out JsonElement text) ||
                    text.ValueKind != JsonValueKind.String ||
                    text.GetString() is not { Length: > 0 } result)
                {
                    throw new ArgumentException($"Missing or invalid OTLP identity '{key}'.", nameof(fields));
                }
                return result;
            }
        }

        private static void ValidateMembers(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty member in node.EnumerateObject())
                {
                    if (!names.Add(member.Name))
                    {
                        throw new ArgumentException("Duplicate OTLP member.", nameof(node));
                    }
                    ValidateMembers(member.Value);
                }
            }
            else if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in node.EnumerateArray())
                {
                    ValidateMembers(item);
                }
            }
        }

        private readonly byte[] m_encoded;
        private readonly int m_offset;
        private readonly int m_length;
    }
}
