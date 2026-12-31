// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Bindings.Planners
{
    /// <summary>
    /// The W3C WoT MQTT binding planner (Editor's Draft). It validates the
    /// <c>mqtt</c> / <c>mqtts</c> href scheme and the <c>mqv:</c> vocabulary
    /// (<c>controlPacket</c>, <c>topic</c>, <c>qos</c>, <c>retain</c>), checks
    /// <c>op</c> compatibility, content type, QoS and topic bounds, and compiles
    /// the form into immutable publish / subscribe metadata. OPC 10101-4 broker
    /// destinations are planned separately from executable raw payload forms.
    /// </summary>
    public sealed class MqttBindingPlanner : WotProtocolBinderBase
    {
        /// <summary>
        /// The MQTT binding vocabulary URI.
        /// </summary>
        public const string BindingUri = "https://www.w3.org/2019/wot/mqtt";

        private static readonly string[] s_schemes = ["mqtt", "mqtts"];

        private static readonly HashSet<string> s_controlPackets = new(StringComparer.OrdinalIgnoreCase)
        {
            "connect", "publish", "subscribe", "unsubscribe", "disconnect"
        };

        /// <inheritdoc/>
        public override WotBindingIdentity Identity { get; } =
            new WotBindingIdentity("w3c.mqtt", "1.0-ed", BindingUri, "W3C WoT MQTT Binding");

        /// <inheritdoc/>
        public override WotBindingCapability Capability { get; } = new WotBindingCapability(
            BindingUri,
            "W3C WoT MQTT Binding (Editor's Draft)",
            WotBindingSources.Mqtt,
            [
                WoTBindingCapabilityEnum.ReadProperty,
                WoTBindingCapabilityEnum.WriteProperty,
                WoTBindingCapabilityEnum.ObserveProperty,
                WoTBindingCapabilityEnum.InvokeAction,
                WoTBindingCapabilityEnum.SubscribeEvent,
                WoTBindingCapabilityEnum.UnsubscribeEvent
            ],
            ["application/json", "text/plain", "application/octet-stream"],
            isExecutable: true);

        /// <inheritdoc/>
        protected override IReadOnlyCollection<string> Schemes => s_schemes;

        /// <inheritdoc/>
        public override WotBindingMatch Match(WotAffordanceForm form, WotBindingSelectionContext context)
        {
            if (IsMqttPubSub(form))
            {
                return WotBindingMatch.Match(WotBindingMatchKind.PinnedRule);
            }
            return MatchStandard(form, context, "mqv:");
        }

        /// <inheritdoc/>
        public override WotBindingCompilation Compile(WotAffordanceForm form, WotBindingPlanContext context)
        {
            if (IsMqttPubSub(form))
            {
                return CompilePubSub(form, context);
            }
            var diagnostics = new List<WotBindingDiagnostic>();
            if (!RequireHref(form, context, diagnostics, out string href))
            {
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }
            if (!TryParseUri(href, out Uri uri) ||
                string.IsNullOrWhiteSpace(uri.Host) ||
                (!string.Equals(uri.Scheme, "mqtt", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(uri.Scheme, "mqtts", StringComparison.OrdinalIgnoreCase)))
            {
                diagnostics.Add(WotBindingDiagnostic.Error(
                    WotBindingDiagnosticCode.InvalidHref,
                    "The href must be an absolute mqtt(s) URI with a broker host.", form.Pointer("href")));
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }

            string topic = form.TryGetString("mqv:topic", out string explicitTopic)
                ? explicitTopic
                : uri.AbsolutePath.TrimStart('/');
            if (string.IsNullOrEmpty(topic))
            {
                diagnostics.Add(WotBindingDiagnostic.Error(
                    WotBindingDiagnosticCode.MissingRequiredField,
                    "No MQTT topic could be resolved from mqv:topic or the href path.",
                    form.Pointer("mqv:topic"), "mqv:topic"));
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }
            if (topic.Length > context.Bounds.MaxTopicLength)
            {
                diagnostics.Add(WotBindingDiagnostic.Error(
                    WotBindingDiagnosticCode.BoundsExceeded,
                    $"The MQTT topic exceeds the maximum length of {context.Bounds.MaxTopicLength}.",
                    form.Pointer("mqv:topic"), "mqv:topic"));
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }
            if (!context.Bounds.AllowMqttWildcardTopics && ContainsMqttWildcard(topic))
            {
                diagnostics.Add(WotBindingDiagnostic.Error(
                    WotBindingDiagnosticCode.InvalidFieldValue,
                    "MQTT topic wildcards are not permitted for a WoT affordance unless explicitly enabled.",
                    form.Pointer("mqv:topic"), "mqv:topic"));
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }

            int qos = 0;
            if (form.TryGetInt32("mqv:qos", out int parsedQos))
            {
                if (parsedQos is < 0 or > 2)
                {
                    diagnostics.Add(WotBindingDiagnostic.Error(
                        WotBindingDiagnosticCode.InvalidFieldValue,
                        "mqv:qos must be 0, 1 or 2.", form.Pointer("mqv:qos"), "mqv:qos"));
                    return WotBindingCompilation.Unsupported([.. diagnostics]);
                }
                qos = parsedQos;
            }

            bool retain = form.TryGetBoolean("mqv:retain", out bool retainValue) && retainValue;

            string? controlPacket = null;
            if (form.TryGetString("mqv:controlPacket", out string packet))
            {
                if (!s_controlPackets.Contains(packet))
                {
                    diagnostics.Add(WotBindingDiagnostic.Warning(
                        WotBindingDiagnosticCode.UnknownVocabularyTerm,
                        $"'{packet}' is not a recognized MQTT control packet.",
                        form.Pointer("mqv:controlPacket"), "mqv:controlPacket"));
                }
                controlPacket = packet;
            }

            if (!ResolveCodec(form, context, diagnostics, out WotPayloadDescriptor payload))
            {
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }
            WotEndpointDescriptor endpoint = MakeEndpoint(uri);
            var addressing = new WotAddressingDescriptor(topic,
                ImmutableDictionary<string, string>.Empty
                    .Add("qos", qos.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Add("retain", retain ? "true" : "false"));
            ImmutableArray<WotCredentialReference> security =
                ResolveSecurity(form, context, ToTransmittedAuthority(uri), diagnostics);

            ImmutableArray<WotCompiledForm>.Builder entries = ImmutableArray.CreateBuilder<WotCompiledForm>();
            foreach ((string op, WoTBindingCapabilityEnum capability) in ResolveOperations(form, diagnostics))
            {
                string method = controlPacket ?? DefaultControlPacket(capability);
                var operation = new WotOperationDescriptor(capability, op, method);
                entries.Add(new WotCompiledForm(
                    Identity, form.Kind, form.AffordanceName, form.JsonPointer, capability, op,
                    endpoint, addressing, operation, payload, security, Capability.IsExecutable));
            }

            if (entries.Count == 0)
            {
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }
            return WotBindingCompilation.Supported(entries.ToImmutable(), [.. diagnostics]);
        }

        /// <summary>
        /// Identifies OPC broker interactions that cannot use a generic href binder.
        /// </summary>
        internal static bool RequiresBrokerBinding(WotAffordanceForm form)
        {
            JsonElement json = form.FormElement;
            return json.ValueKind == JsonValueKind.Object &&
                (Protocol(json) is "MqttForm" or "AmqpForm" or "KafkaForm" or "conflict" ||
                    HasMqttAddress(json) ||
                    json.TryGetProperty("wot:brokerUrl", out _));
        }

        private static bool IsMqttPubSub(WotAffordanceForm form)
        {
            JsonElement json = form.FormElement;
            return json.ValueKind == JsonValueKind.Object &&
                (Protocol(json) == "MqttForm" ||
                    HasMqttAddress(json) ||
                    ((form.Href?.StartsWith("mqtt:", StringComparison.OrdinalIgnoreCase) == true ||
                        form.Href?.StartsWith("mqtts:", StringComparison.OrdinalIgnoreCase) == true) &&
                        (json.TryGetProperty("uav:messageSchema", out _) ||
                            json.TryGetProperty("uav:dataSetWriterId", out _) ||
                            RequiresBrokerBinding(form))));
        }

        private static bool HasMqttAddress(JsonElement json)
        {
            return json.TryGetProperty("mqv:hasTopicName", out _) ||
                json.TryGetProperty("mqv:hasTopicFilters", out _) ||
                json.TryGetProperty("mqv:hasQoSFlag", out _);
        }

        private static string? Protocol(JsonElement json)
        {
            if (!json.TryGetProperty("@type", out JsonElement types))
            {
                return null;
            }
            if (types.ValueKind != JsonValueKind.Array)
            {
                return Classifier(types);
            }
            string? protocol = null;
            foreach (JsonElement item in types.EnumerateArray())
            {
                if (Classifier(item) is string name)
                {
                    if (protocol != null)
                    {
                        return "conflict";
                    }
                    protocol = name;
                }
            }
            return protocol;

            static string? Classifier(JsonElement value)
            {
                const string ns = WotBindingConformance.VocabularyNamespace;
                return value.ValueKind != JsonValueKind.String ? null : value.GetString() switch
                {
                    "uav:MqttForm" or ns + "MqttForm" => "MqttForm",
                    "uav:AmqpForm" or ns + "AmqpForm" => "AmqpForm",
                    "uav:KafkaForm" or ns + "KafkaForm" => "KafkaForm",
                    "uav:ClientServerForm" or ns + "ClientServerForm" => "ClientServerForm",
                    _ => null
                };
            }
        }

        private WotBindingCompilation CompilePubSub(WotAffordanceForm form, WotBindingPlanContext context)
        {
            JsonElement json = form.FormElement;
            string? protocol = Protocol(json);
            bool explicitBroker = json.TryGetProperty("wot:brokerUrl", out JsonElement address);
            if (protocol is not (null or "MqttForm") ||
                (protocol == null && explicitBroker) ||
                json.TryGetProperty("wot:amqpNodeAddress", out _) ||
                json.TryGetProperty("wot:kafkaTopic", out _))
            {
                return Invalid("@type", "Expected one MQTT address without other protocol bindings.");
            }
            string? broker = protocol == null ? form.Href : context.BaseUri;
            if (explicitBroker)
            {
                broker = address.ValueKind == JsonValueKind.String ? address.GetString() : null;
            }
            if (string.IsNullOrEmpty(broker) ||
                broker!.Length > context.Bounds.MaxUriLength ||
                !TryParseUri(broker, out Uri uri) ||
                uri.Scheme is not ("mqtt" or "mqtts") ||
                string.IsNullOrEmpty(uri.Host) ||
                uri.Port == 0 ||
                !uri.IsWellFormedOriginalString() ||
                uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 ||
                uri.Fragment.Length != 0 ||
                uri.AbsolutePath is not ("" or "/") ||
                broker.Contains('@', StringComparison.Ordinal) ||
                HasBrokerPath(broker, uri))
            {
                return Invalid(protocol == null ? "href" : "wot:brokerUrl", "Expected an absolute MQTT broker URI.");
            }
            bool publication = form.HasOperation("observeproperty") || form.HasOperation("subscribeevent");
            bool action = form.HasOperation("invokeaction");
            bool subscription = form.HasOperation("writeproperty");
            if ((publication ? 1 : 0) + (subscription ? 1 : 0) + (action ? 1 : 0) != 1)
            {
                return Invalid("op", "Expected one publication, subscription or action direction.");
            }
            const string filters = "mqv:hasTopicFilters";
            const string name = "mqv:hasTopicName";
            string member = publication ? filters : name;
            if (json.TryGetProperty(publication ? name : filters, out _) ||
                !form.TryGetString(member, out string topic) ||
                topic.Length == 0 ||
                topic.Length > context.Bounds.MaxTopicLength ||
                Encoding.UTF8.GetByteCount(topic) > ushort.MaxValue ||
                ContainsMqttWildcard(topic) ||
                topic.Contains('\0', StringComparison.Ordinal) ||
                (!action && topic.StartsWith("$share/", StringComparison.Ordinal)))
            {
                return Invalid(member, "Expected one concrete MQTT topic for the consumer operation.");
            }
            if (!form.TryGetString("mqv:hasQoSFlag", out string qos) ||
                qos is not ("0" or "1" or "2") ||
                (action && qos == "0"))
            {
                return Invalid("mqv:hasQoSFlag", "Expected a string QoS of 0, 1 or 2, and at least 1 for actions.");
            }
            var diagnostics = new List<WotBindingDiagnostic>();
            if (!ResolveCodec(form, context, diagnostics, out WotPayloadDescriptor payload))
            {
                return WotBindingCompilation.Unsupported([.. diagnostics]);
            }
            int port = uri.Port < 0 ? (uri.Scheme == "mqtts" ? 8883 : 1883) : uri.Port;
            WotEndpointDescriptor endpoint = MakeEndpoint(new UriBuilder(uri) { Port = port }.Uri);
            ImmutableArray<WotCredentialReference> security =
                ResolveSecurity(form, context, endpoint.BaseUri, diagnostics);
            var addressing = new WotAddressingDescriptor(topic,
                ImmutableDictionary<string, string>.Empty.Add("qos", qos).Add("pubsub", "true"));
            ImmutableArray<WotCompiledForm>.Builder entries = ImmutableArray.CreateBuilder<WotCompiledForm>();
            foreach ((string op, WoTBindingCapabilityEnum capability) in ResolveOperations(form, diagnostics))
            {
                if (capability is not (WoTBindingCapabilityEnum.ObserveProperty or
                    WoTBindingCapabilityEnum.SubscribeEvent or WoTBindingCapabilityEnum.WriteProperty or
                    WoTBindingCapabilityEnum.InvokeAction))
                {
                    return Invalid("op", "Unsupported MQTT PubSub operation.");
                }
                var operation = new WotOperationDescriptor(capability, op, publication ? "subscribe" : "publish");
                entries.Add(new WotCompiledForm(
                    Identity, form.Kind, form.AffordanceName, form.JsonPointer, capability, op,
                    endpoint, addressing, operation, payload, security, isExecutable: false));
            }
            return entries.Count == 0
                ? WotBindingCompilation.Unsupported([.. diagnostics])
                : WotBindingCompilation.Supported(entries.ToImmutable(), [.. diagnostics]);

            WotBindingCompilation Invalid(string term, string message)
            {
                return WotBindingCompilation.Unsupported(WotBindingDiagnostic.Error(
                    WotBindingDiagnosticCode.InvalidFieldValue, message, form.Pointer(term), term));
            }

            static bool HasBrokerPath(string address, Uri parsed)
            {
                // Uri resolves dot segments before exposing AbsolutePath.
                ReadOnlySpan<char> authority = address.AsSpan(parsed.Scheme.Length + 3);
                int slash = authority.IndexOf('/');
                return slash >= 0 && slash != authority.Length - 1;
            }
        }

        private static string DefaultControlPacket(WoTBindingCapabilityEnum operation)
        {
            return operation switch
            {
                WoTBindingCapabilityEnum.WriteProperty => "publish",
                WoTBindingCapabilityEnum.InvokeAction => "publish",
                _ => "subscribe"
            };
        }

        private static bool ContainsMqttWildcard(string topic)
        {
            return topic.Contains('#', StringComparison.Ordinal) || topic.Contains('+', StringComparison.Ordinal);
        }
    }
}
