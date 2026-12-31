// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Immutable;
using System.Text.Json;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Bindings
{
    /// <summary>
    /// Extracts the interaction-affordance forms (property / action / event) from
    /// a WoT Thing Description or Thing Model so binders can classify and compile
    /// them. Extraction is read-only, reflection-free and never performs transport
    /// I/O. Default <c>op</c> values are resolved per the WoT specification when a
    /// form omits them, and per-form security requirements fall back to the
    /// Thing-level default.
    /// </summary>
    public static class WotFormExtractor
    {
        /// <summary>
        /// Extracts the affordance forms from a WoT document.
        /// </summary>
        /// <param name="document">The serialized WoT document.</param>
        /// <param name="maxJsonDepth">The max JSON depth.</param>
        /// <returns>The extracted affordance forms.</returns>
        /// <exception cref="FormatException">An ordinary TD version object has no instance member.</exception>
        public static ImmutableArray<WotAffordanceForm> Extract(
            ReadOnlyMemory<byte> document, int maxJsonDepth = 64)
        {
            return Extract(document, WotBindingProcessingMode.Current, maxJsonDepth);
        }

        /// <summary>
        /// Extracts affordance forms using an explicitly selected Binding interpretation.
        /// </summary>
        /// <param name="document">The serialized WoT document.</param>
        /// <param name="processingMode">The consumer-selected OPC UA Binding processing mode.</param>
        /// <param name="maxJsonDepth">The max JSON depth.</param>
        /// <returns>The extracted affordance forms.</returns>
        /// <exception cref="FormatException">An ordinary TD version object has no instance member.</exception>
        public static ImmutableArray<WotAffordanceForm> Extract(
            ByteString document,
            WotBindingProcessingMode processingMode,
            int maxJsonDepth = 64)
        {
            return Extract(document.Memory, processingMode, maxJsonDepth);
        }

        private static ImmutableArray<WotAffordanceForm> Extract(
            ReadOnlyMemory<byte> document,
            WotBindingProcessingMode processingMode,
            int maxJsonDepth)
        {
            if (processingMode is not (
                WotBindingProcessingMode.Current or WotBindingProcessingMode.PublishedOneZero))
            {
                throw new ArgumentOutOfRangeException(nameof(processingMode));
            }

            WotDocument json;
            try
            {
                var options = new WotNodeSetConverterOptions
                {
                    MaxJsonDepth = maxJsonDepth <= 0 ? 64 : maxJsonDepth,
                    MaxJsonDocumentSize = Math.Max(1, document.Length)
                };
                json = WotDocument.Parse(document, options);
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                // Malformed JSON cannot supply forms.
                return [];
            }
            using (json)
            {
                WotBindingPlanRequest.EnsureOrdinaryDocument(json);
                return Extract(json, processingMode == WotBindingProcessingMode.PublishedOneZero);
            }
        }

        /// <summary>
        /// Extracts the affordance forms from a parsed WoT document.
        /// </summary>
        /// <param name="document">The WoT document.</param>
        /// <param name="allowNumericBrowsePathPrefixes">Whether numeric BrowseName prefixes use the document context.</param>
        internal static ImmutableArray<WotAffordanceForm> Extract(
            WotDocument document,
            bool allowNumericBrowsePathPrefixes = false)
        {
            ImmutableArray<WotAffordanceForm>.Builder forms = ImmutableArray.CreateBuilder<WotAffordanceForm>();
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return forms.ToImmutable();
            }
            ImmutableArray<string> security = ReadSecurity(document.RootElement);
            Collect(
                document, "properties", WotAffordanceKind.Property, security, forms,
                allowNumericBrowsePathPrefixes);
            Collect(
                document, "actions", WotAffordanceKind.Action, security, forms,
                allowNumericBrowsePathPrefixes);
            Collect(
                document, "events", WotAffordanceKind.Event, security, forms,
                allowNumericBrowsePathPrefixes);
            return forms.ToImmutable();
        }

        private static void Collect(
            WotDocument document,
            string collection,
            WotAffordanceKind kind,
            ImmutableArray<string> thingSecurity,
            ImmutableArray<WotAffordanceForm>.Builder forms,
            bool allowNumericBrowsePathPrefixes)
        {
            if (!document.RootElement.TryGetProperty(collection, out JsonElement affordances) ||
                affordances.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (JsonProperty affordance in affordances.EnumerateObject())
            {
                if (affordance.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                WotPayloadSchema payloadSchema = Wot.WotNodeSetConverter.CapturePayloadSchema(
                    document, kind switch
                    {
                        WotAffordanceKind.Property => Wot.WotAffordanceKind.Property,
                        WotAffordanceKind.Action => Wot.WotAffordanceKind.Action,
                        _ => Wot.WotAffordanceKind.Event
                    }, affordance.Value);
                JsonElement affordanceElement = affordance.Value.Clone();
                string affordanceName = affordance.Name;
                (double? Minimum, double? Maximum)? engineeringRange = null;
                if (kind == WotAffordanceKind.Property &&
                    affordanceElement.TryGetProperty("uav:percentDeadband", out _) &&
                    !WotNodeSetConverter.TryReadPropertyEngineeringRange(
                        document, affordanceName, out engineeringRange))
                {
                    engineeringRange = null;
                }
                string affordancePointer = "/" +
                    collection +
                    "/" +
                    WotAffordanceForm.EscapePointerToken(affordanceName);

                if (!affordanceElement.TryGetProperty("forms", out JsonElement formsElement) ||
                    formsElement.ValueKind != JsonValueKind.Array)
                {
                    // An affordance without forms still requires a binder; emit a
                    // formless descriptor so a strict closure treats it as
                    // unsupported.
                    forms.Add(new WotAffordanceForm(
                        kind, affordanceName, DefaultOperations(kind, affordanceElement),
                        null, null, null, thingSecurity, affordancePointer + "/forms",
                        default, affordanceElement)
                    {
                        PayloadSchema = payloadSchema,
                        UsesDefaultOperations = true,
                        AdvertisedEngineeringRange = engineeringRange
                    });
                    continue;
                }

                int index = 0;
                foreach (JsonElement form in formsElement.EnumerateArray())
                {
                    string formPointer = affordancePointer +
                        "/forms/" +
                        index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    index++;
                    if (form.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    JsonElement formElement = form.Clone();
                    ImmutableArray<string> authoredOps = ReadAuthoredOperations(formElement);
                    ImmutableArray<string> ops = authoredOps.IsEmpty
                        ? DefaultOperations(kind, affordanceElement)
                        : authoredOps;
                    ImmutableArray<string> security = ReadSecurity(formElement);
                    if (security.IsEmpty)
                    {
                        security = thingSecurity;
                    }
                    forms.Add(new WotAffordanceForm(
                        kind,
                        affordanceName,
                        ops,
                        GetString(formElement, "href"),
                        GetString(formElement, "contentType"),
                        GetString(formElement, "subprotocol"),
                        security,
                        formPointer,
                        formElement,
                        affordanceElement)
                    {
                        PayloadSchema = payloadSchema,
                        UsesDefaultOperations = authoredOps.IsEmpty,
                        AdvertisedEngineeringRange = engineeringRange
                    }.WithBrowsePathCapture(document, allowNumericBrowsePathPrefixes));
                }
            }
        }

        private static ImmutableArray<string> ReadAuthoredOperations(JsonElement form)
        {
            if (form.TryGetProperty("op", out JsonElement op))
            {
                if (op.ValueKind == JsonValueKind.String)
                {
                    string? single = op.GetString();
                    return string.IsNullOrEmpty(single) ? [] : [single!];
                }
                if (op.ValueKind == JsonValueKind.Array)
                {
                    ImmutableArray<string>.Builder builder = ImmutableArray.CreateBuilder<string>();
                    foreach (JsonElement item in op.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? value = item.GetString();
                            if (!string.IsNullOrEmpty(value))
                            {
                                builder.Add(value!);
                            }
                        }
                    }
                    return builder.ToImmutable();
                }
            }
            return [];
        }

        private static ImmutableArray<string> DefaultOperations(
            WotAffordanceKind kind, JsonElement affordance)
        {
            switch (kind)
            {
                case WotAffordanceKind.Action:
                    return ["invokeaction"];
                case WotAffordanceKind.Event:
                    return ["subscribeevent", "unsubscribeevent"];
                default:
                    bool readOnly = GetBool(affordance, "readOnly");
                    bool writeOnly = GetBool(affordance, "writeOnly");
                    bool observable = GetBool(affordance, "observable");
                    ImmutableArray<string>.Builder builder = ImmutableArray.CreateBuilder<string>();
                    if (!writeOnly)
                    {
                        builder.Add("readproperty");
                    }
                    if (!readOnly)
                    {
                        builder.Add("writeproperty");
                    }
                    if (observable)
                    {
                        builder.Add("observeproperty");
                        builder.Add("unobserveproperty");
                    }
                    if (builder.Count == 0)
                    {
                        builder.Add("readproperty");
                    }
                    return builder.ToImmutable();
            }
        }

        private static ImmutableArray<string> ReadSecurity(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("security", out JsonElement security))
            {
                return [];
            }
            if (security.ValueKind == JsonValueKind.String)
            {
                string? single = security.GetString();
                return string.IsNullOrEmpty(single)
                    ? []
                    : [single!];
            }
            if (security.ValueKind == JsonValueKind.Array)
            {
                ImmutableArray<string>.Builder builder = ImmutableArray.CreateBuilder<string>();
                foreach (JsonElement item in security.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? value = item.GetString();
                        if (!string.IsNullOrEmpty(value))
                        {
                            builder.Add(value!);
                        }
                    }
                }
                return builder.ToImmutable();
            }
            return [];
        }

        private static string? GetString(JsonElement element, string property)
        {
            return element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(property, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static bool GetBool(JsonElement element, string property)
        {
            return element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(property, out JsonElement value) &&
                value.ValueKind == JsonValueKind.True;
        }
    }
}
