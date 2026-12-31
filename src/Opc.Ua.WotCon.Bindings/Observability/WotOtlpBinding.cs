// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Net.Http;
using System.Text.Json;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Bindings.Observability
{
    /// <summary>
    /// The OTLP services selected by a live binding.
    /// </summary>
    [Flags]
    public enum WotOtlpSignal
    {
        /// <summary>
        /// No service selected.
        /// </summary>
        None = 0,

        /// <summary>
        /// Metric points.
        /// </summary>
        Metrics = 1,

        /// <summary>
        /// Log records.
        /// </summary>
        Logs = 2,

        /// <summary>
        /// Spans.
        /// </summary>
        Traces = 4
    }

    /// <summary>
    /// Effective limits for a single serial HTTP sender. Durations are in milliseconds.
    /// </summary>
    public sealed record WotOtlpLimits(
        int QueueRecords,
        int QueueBytes,
        int QueueAgeMs,
        bool DiscardIncoming,
        int RequestBytes,
        int BatchDelayMs,
        int TimeoutMs,
        int MaxRetries);

    /// <summary>
    /// An operator-configured OTLP/HTTP receiver. Credentials are supplied separately
    /// for each request by the approved credential provider.
    /// </summary>
    public sealed class WotOtlpReceiver
    {
        /// <summary>
        /// Captures an exact receiver revision and a local bearer credential reference.
        /// </summary>
        public WotOtlpReceiver(
            string name,
            string revision,
            string address,
            bool isBase,
            string credentialReference,
            ArrayOf<KeyValuePair<string, string>> headers = default)
        {
            Name = !string.IsNullOrEmpty(name) ? name : throw new ArgumentException("Missing name.", nameof(name));
            Revision = !string.IsNullOrEmpty(revision) ? revision :
                throw new ArgumentException("Missing receiver revision.", nameof(revision));
            CredentialReference = !string.IsNullOrWhiteSpace(credentialReference) ? credentialReference :
                throw new ArgumentException("Missing credential reference.", nameof(credentialReference));
            Address = address ?? throw new ArgumentNullException(nameof(address));
            IsBase = isBase;
            var captured = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!headers.IsEmpty)
            {
                using var validation = new HttpRequestMessage();
                foreach (KeyValuePair<string, string> header in headers)
                {
                    if (string.IsNullOrEmpty(header.Key) ||
                        header.Value == null ||
                        header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                        header.Value.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
                        captured.ContainsKey(header.Key))
                    {
                        throw new FormatException($"Invalid additional request header on receiver '{Name}'.");
                    }
                    validation.Headers.Add(header.Key, header.Value);
                    captured.Add(header.Key, header.Value);
                }
            }
            Headers = captured.ToImmutable();
        }

        /// <summary>
        /// Gets the exact local receiver name.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the operator's configuration revision for policy revalidation.
        /// </summary>
        public string Revision { get; }

        /// <summary>
        /// Gets the operator's HTTPS base or single-service address.
        /// </summary>
        public string Address { get; }

        /// <summary>
        /// Gets whether the service path must be appended.
        /// </summary>
        public bool IsBase { get; }

        /// <summary>
        /// Gets the local reference, never the bearer credential itself.
        /// </summary>
        public string CredentialReference { get; }

        /// <summary>
        /// Gets validated non-credential headers.
        /// </summary>
        internal ImmutableDictionary<string, string> Headers { get; }
    }

    /// <summary>
    /// An immutable live OTLP/HTTP JSON declaration extracted from a resolved view.
    /// Reading a declaration neither authorizes it nor opens a connection.
    /// </summary>
    public sealed class WotOtlpBinding
    {
        private WotOtlpBinding(
            string name,
            WotOtlpSignal signals,
            Uri address,
            bool isBase,
            bool gzip,
            WotOtlpReceiver receiver,
            WotOtlpLimits limits)
        {
            Name = name;
            Signals = signals;
            m_address = address;
            m_isBase = isBase;
            Gzip = gzip;
            Receiver = receiver;
            Limits = limits;
        }

        /// <summary>
        /// Gets the binding name in the view.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the supported services selected by the declaration.
        /// </summary>
        public WotOtlpSignal Signals { get; }

        /// <summary>
        /// Gets whether the request is compressed after batching.
        /// </summary>
        public bool Gzip { get; }

        /// <summary>
        /// Gets the operator configuration selected for this binding.
        /// </summary>
        public WotOtlpReceiver Receiver { get; }

        /// <summary>
        /// Gets the effective limits after applying view and binding overrides.
        /// </summary>
        public WotOtlpLimits Limits { get; }

        /// <summary>
        /// Resolves a delivery declaration against the approved HTTP receivers for this owner.
        /// The host must recheck approval for this exact revision before activation and dispatch.
        /// </summary>
        /// <exception cref="FormatException">The requested declaration is absent, invalid or unsupported.</exception>
        public static WotOtlpBinding FromView(
            WotDocument view,
            string name,
            ArrayOf<WotOtlpReceiver> approvedReceivers)
        {
            if (view is null)
            {
                throw new ArgumentNullException(nameof(view));
            }
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("A binding name is required.", nameof(name));
            }
            if (view.Kind != WotDocumentKind.ThingDescription || WotProjection.IsProjection(view))
            {
                throw new FormatException("Expected a resolved export TD, not a template or projection plan.");
            }
            Dictionary<string, JsonElement> root = Members(view, view.RootElement, root: true);
            if (Text(Get(root, "wot:scenario")) != Vocabulary + "Export" || Text(Get(root, "mode")) != "delivery")
            {
                throw new FormatException("Expected the Export scenario and root obs:mode 'delivery'.");
            }
            JsonElement exports = Get(root, "exports");
            if (exports.ValueKind != JsonValueKind.Array ||
                exports.GetArrayLength() != 1 ||
                root.ContainsKey("record") ||
                root.ContainsKey("replay"))
            {
                throw new FormatException("Expected one obs:exports entry and no recording or replay.");
            }
            Dictionary<string, JsonElement> selected = Members(view, exports[0]);
            if (Text(Get(selected, "name")) != name ||
                Expand(view, Text(Get(selected, "@type"))) != "OtlpHttp" ||
                Text(Get(selected, "encoding")) != "json" ||
                selected.ContainsKey("replayOnly"))
            {
                throw new FormatException("A live OTLP/HTTP binding with explicit JSON encoding is required.");
            }
            bool gzip = OptionalText(selected, "compression", "none") switch
            {
                "none" => false,
                "gzip" => true,
                _ => throw new FormatException("Unsupported OTLP compression.")
            };
            WotOtlpSignal signals = ReadSignals(Get(selected, "signals"));
            string receiverName = Text(Get(selected, "receiver"));
            WotOtlpReceiver? receiver = null;
            foreach (WotOtlpReceiver candidate in approvedReceivers)
            {
                if (candidate == null)
                {
                    throw new ArgumentException("Null receiver configuration.", nameof(approvedReceivers));
                }
                if (candidate.Name == receiverName)
                {
                    receiver = receiver == null ? candidate :
                        throw new FormatException($"Ambiguous OTLP/HTTP receiver '{receiverName}'.");
                }
            }
            if (receiver == null)
            {
                throw new FormatException($"No approved OTLP/HTTP receiver '{receiverName}'.");
            }
            if (!receiver.IsBase && !IsSingleSignal(signals))
            {
                throw new FormatException($"Receiver '{receiverName}' requires one signal for an exact endpoint.");
            }
            string url = receiver.Address;
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.IndexOfAny(['?', '#', '{', '}', '\\']) >= 0 ||
                !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                !uri.IsWellFormedOriginalString() ||
                uri.Scheme != Uri.UriSchemeHttps ||
                uri.Authority.Length == 0 ||
                uri.UserInfo.Length != 0 ||
                url.StartsWith("https://@", StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException("Expected an HTTPS address without user information or parameters.");
            }
            Dictionary<string, JsonElement> settings = root.TryGetValue("settings", out JsonElement global)
                ? Members(view, global)
                : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (string key in settings.Keys)
            {
                if (!IsDeliveryLimit(key) &&
                    key is not ("maxDepth" or "maxSelections" or "snapshotValidityMs" or
                        "maxPending" or "maxIdentifiers" or "pendingTimeoutMs" or "replayWindowMs"))
                {
                    throw new FormatException("Unknown observability setting.");
                }
            }
            foreach (KeyValuePair<string, JsonElement> entry in selected)
            {
                if (IsDeliveryLimit(entry.Key))
                {
                    settings[entry.Key] = entry.Value;
                }
                else if (entry.Key is not ("@type" or "name" or "signals" or "receiver" or "encoding" or "compression"))
                {
                    throw new FormatException("Unknown OTLP binding member.");
                }
            }
            if (Limit(settings, "workers", 1) != 1)
            {
                throw new FormatException("Only one worker per binding is supported.");
            }
            var limits = new WotOtlpLimits(
                Limit(settings, "queueRecords", 2048),
                Limit(settings, "queueBytes", 16777216),
                Limit(settings, "queueAgeMs", 60000),
                OptionalText(settings, "overflow", "oldest") switch
                {
                    "incoming" => true,
                    "oldest" => false,
                    _ => throw new FormatException("Unknown queue overflow policy.")
                },
                Limit(settings, "requestBytes", 4194304),
                Limit(settings, "batchDelayMs", 1000),
                Limit(settings, "timeoutMs", 10000),
                Limit(settings, "maxRetries", 3));
            return new WotOtlpBinding(name, signals, uri, receiver.IsBase, gzip, receiver, limits);
        }

        /// <summary>
        /// Gets the exact destination to approve for a selected service.
        /// </summary>
        public Uri GetEndpoint(WotOtlpSignal signal)
        {
            if (!IsSingleSignal(signal) || (Signals & signal) == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(signal));
            }
            if (!m_isBase)
            {
                return m_address;
            }
            string path = signal switch
            {
                WotOtlpSignal.Metrics => "v1/metrics",
                WotOtlpSignal.Logs => "v1/logs",
                _ => "v1/traces"
            };
            string url = m_address.AbsoluteUri;
            return new Uri(url + (url.EndsWith('/', StringComparison.Ordinal) ? string.Empty : "/") + path);
        }

        private static bool IsSingleSignal(WotOtlpSignal signal)
        {
            return signal is WotOtlpSignal.Metrics or WotOtlpSignal.Logs or WotOtlpSignal.Traces;
        }

        private static bool IsDeliveryLimit(string key)
        {
            return key is "queueRecords" or "queueBytes" or "queueAgeMs" or "overflow" or
                "requestBytes" or "batchDelayMs" or "timeoutMs" or "maxRetries" or "workers";
        }

        private static WotOtlpSignal ReadSignals(JsonElement services)
        {
            if (services.ValueKind != JsonValueKind.Array || services.GetArrayLength() == 0)
            {
                throw new FormatException("Expected at least one signal.");
            }
            WotOtlpSignal signals = WotOtlpSignal.None;
            foreach (JsonElement service in services.EnumerateArray())
            {
                WotOtlpSignal signal = Text(service) switch
                {
                    "metrics" => WotOtlpSignal.Metrics,
                    "logs" => WotOtlpSignal.Logs,
                    "traces" => WotOtlpSignal.Traces,
                    _ => throw new FormatException("Unsupported OTLP signal.")
                };
                if ((signals & signal) != 0)
                {
                    throw new FormatException("Duplicate OTLP signal.");
                }
                signals |= signal;
            }
            return signals;
        }

        private static Dictionary<string, JsonElement> Members(WotDocument view, JsonElement node, bool root = false)
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("Expected an object.");
            }
            var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in node.EnumerateObject())
            {
                string? key = property.Name == "@type" || (root && property.Name == "wot:scenario")
                    ? property.Name : Expand(view, property.Name);
                if (root && key is not ("wot:scenario" or "mode" or "exports" or "settings" or "record" or "replay"))
                {
                    continue;
                }
                if (key is null || members.ContainsKey(key))
                {
                    throw new FormatException("Duplicate or unrecognized delivery member.");
                }
                members.Add(key, property.Value);
            }
            return members;
        }

        private static string? Expand(WotDocument view, string term)
        {
            if (term.StartsWith(Vocabulary, StringComparison.Ordinal))
            {
                return term[Vocabulary.Length..];
            }
            int separator = term.IndexOf(':', StringComparison.Ordinal);
            return separator > 0 && view.TryGetContextPrefix(term[..separator], out string ns) && ns == Vocabulary
                ? term[(separator + 1)..]
                : null;
        }

        private static JsonElement Get(Dictionary<string, JsonElement> members, string key)
        {
            return members.TryGetValue(key, out JsonElement value)
                ? value
                : throw new FormatException($"Missing OTLP member '{key}'.");
        }

        private static string Text(JsonElement value)
        {
            return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
                ? text
                : throw new FormatException("Expected a non-empty string.");
        }

        private static string OptionalText(Dictionary<string, JsonElement> members, string key, string fallback)
        {
            return members.TryGetValue(key, out JsonElement value) ? Text(value) : fallback;
        }

        private static int Limit(Dictionary<string, JsonElement> settings, string key, int fallback)
        {
            if (!settings.TryGetValue(key, out JsonElement node))
            {
                return fallback;
            }
            return node.ValueKind == JsonValueKind.Number &&
                node.TryGetInt32(out int value) &&
                (key == "maxRetries" ? value is >= 0 and < int.MaxValue : value > 0)
                ? value
                : throw new FormatException($"Unsupported value for '{key}'.");
        }

        /// <summary>
        /// The vocabulary identifying outbound OTLP credential references.
        /// </summary>
        internal const string Vocabulary = "http://opcfoundation.org/UA/WoT-Observability/";

        private readonly Uri m_address;
        private readonly bool m_isBase;
    }
}
