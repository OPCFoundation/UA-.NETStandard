// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Text.Json;
using Opc.Ua.Wot;

namespace Opc.Ua.OpenUsd.Server.PubSub
{
    /// <summary>
    /// Checks the exact processing documents for the single direct cyclic Double field.
    /// </summary>
    /// <remarks>
    /// Correlation against supplied revision facts is not admission. The caller still needs a
    /// committed generation and deployment authorization before constructing a sender or receiver.
    /// This helper does not resolve a document, interpret target annotations or validate a payload.
    /// </remarks>
    internal static class OpenUsdCyclicProcessingDocuments
    {
        /// <summary>
        /// Verifies the exact pinned bytes and their mutually consistent native field association.
        /// Returns no authority or activation token.
        /// </summary>
        internal static void Verify(
            Edition edition,
            OpenUsdCyclicNativeDeclaration.Field native,
            Selection selection,
            Representation descriptor,
            Representation view,
            Representation schema,
            Representation source)
        {
            if (edition != BindingEdition)
            {
                throw new NotSupportedException("The selected processing document edition is not supported.");
            }
            if (selection is null)
            {
                throw new ArgumentNullException(nameof(selection));
            }
            if (native.Id == Uuid.Empty || native.BuiltInType != BuiltInType.Double || native.Variable.IsNull ||
                selection.Publication.IsNull || string.IsNullOrEmpty(selection.DescriptorId) ||
                string.IsNullOrEmpty(selection.DescriptorVersion) ||
                !Uri.IsWellFormedUriString(selection.ThingId, UriKind.Absolute) ||
                string.IsNullOrEmpty(selection.ThingVersion) ||
                !Uri.IsWellFormedUriString(selection.SourceThingId, UriKind.Absolute) ||
                string.IsNullOrEmpty(selection.Affordance) ||
                selection.SourceFragment?.StartsWith("#/properties/", StringComparison.Ordinal) != true)
            {
                throw new InvalidOperationException("The exact selected cyclic document identities are incomplete.");
            }

            using JsonDocument descriptorDocument = OpenExact(selection.Descriptor, descriptor);
            using JsonDocument viewDocument = OpenExact(selection.View, view);
            using JsonDocument schemaDocument = OpenExact(selection.Schema, schema);
            using JsonDocument sourceDocument = OpenExact(selection.Source, source);

            JsonElement root = descriptorDocument.RootElement;
            JsonElement entries = Property(root, "entries");
            JsonElement description = SelectEntry(entries, "thingdescription");
            JsonElement schemaEntry = SelectEntry(entries, "schema");
            JsonElement writer = SelectEntry(entries, "opcuawriter");
            string publisher = $"{native.Writer.PublisherId.Type}:{native.Writer.PublisherId}";
            if (Text(root, "descriptorid") != selection.DescriptorId ||
                Text(root, "versionid") != selection.DescriptorVersion ||
                Text(description, "url") != selection.View.Location.OriginalString ||
                Text(description, "affordanceselector") != selection.Affordance ||
                Text(schemaEntry, "url") != selection.Schema.Location.OriginalString ||
                Text(writer, "opcuapublisherid") != publisher || !MatchesWriter(writer, "opcuadatasetwriterid", native))
            {
                throw new InvalidOperationException(
                    "The Descriptor does not match the selected view, schema or writer.");
            }

            JsonElement td = viewDocument.RootElement;
            if (Text(td, "id") != selection.ThingId ||
                Text(Property(td, "version"), "instance") != selection.ThingVersion ||
                Text(td, "uav:publisherId") != publisher ||
                !selection.Affordance.StartsWith("/properties/", StringComparison.Ordinal) ||
                !WotDocument.TryEvaluatePointer(td, selection.Affordance, out JsonElement affordance))
            {
                throw new InvalidOperationException(
                    "The Descriptor does not identify the exact resolved TD affordance.");
            }

            JsonElement form = OnlyArrayItem(Property(affordance, "forms"));
            if (ArrayText(Property(affordance, "@type")) != "uav:dataSet" ||
                Property(affordance, "readOnly").ValueKind != JsonValueKind.True ||
                !MatchesWriter(form, "uav:dataSetWriterId", native) ||
                Text(form, "uav:messageSchema") != selection.Schema.Location.OriginalString ||
                Text(form, "uav:headerLayoutUri") != "http://opcfoundation.org/UA/PubSub-Layouts/JSON-Minimal" ||
                Text(form, "uav:fieldEncoding") != "RawData" || Text(form, "contentType") != "application/json" ||
                ArrayText(Property(form, "op")) != "observeproperty")
            {
                throw new InvalidOperationException("The resolved TD has no exact cyclic JSON-Minimal form.");
            }

            JsonElement field = OnlyNamedProperty(Property(affordance, "properties"), native.Name);
            JsonElement member = Property(field, "uav:publicationMember");
            string? from = Text(field, "uav:resolvedFrom");
            if (ArrayText(Property(affordance, "uav:fieldOrder")) != native.Name ||
                !NodeId.TryParse(Text(field, "uav:dataTypeId") ?? string.Empty, out NodeId dataType) ||
                dataType != native.DataType ||
                !ExpandedNodeId.TryParse(Text(member, "publication") ?? string.Empty, out ExpandedNodeId publication) ||
                publication != selection.Publication ||
                !ExpandedNodeId.TryParse(Text(member, "sourceNode") ?? string.Empty, out ExpandedNodeId variable) ||
                variable != native.Variable ||
                !Guid.TryParseExact(Text(member, "dataSetFieldId"), "D", out Guid fieldId) ||
                new Uuid(fieldId) != native.Id || from != selection.Source.Location.OriginalString +
                    selection.SourceFragment)
            {
                throw new InvalidOperationException(
                    "The resolved field does not match the selected native declaration.");
            }
            VerifySource(td, field, sourceDocument.RootElement, selection, native);

            JsonElement payload = schemaDocument.RootElement;
            if (Text(payload, "$id") != selection.Schema.Location.OriginalString ||
                Text(payload, "type") != "object" ||
                OnlyNamedProperty(Property(payload, "properties"), native.Name).ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("The pinned payload schema does not describe the selected field.");
            }
        }

        /// <summary>
        /// Identifies the only supported interpretation of the exact document shape.
        /// </summary>
        internal static Edition BindingEdition { get; } = new(
            "ae2cf440101f16209033e82c35196edb05451e6a",
            "7c84d94d49b3fad11312734158e63504dab38e4f",
            "6ac67d40c38e63621d32f29c9f1a0d69c2d583da");

        /// <summary>
        /// Explicit Binding, WoT and CloudEvents editions, not inferred from JSON shape.
        /// </summary>
        internal readonly record struct Edition(string Binding, string Wot, string CloudEvents);

        /// <summary>
        /// Exact acquisition location and digest required for one processing document.
        /// </summary>
        internal sealed record DocumentPin(Uri Location, string Sha256);

        /// <summary>
        /// Supplied exact document pins and expected identities; not a proof of authorization.
        /// </summary>
        internal sealed record Selection(
            DocumentPin Descriptor,
            DocumentPin View,
            DocumentPin Schema,
            DocumentPin Source,
            string DescriptorId,
            string DescriptorVersion,
            string ThingId,
            string ThingVersion,
            string Affordance,
            ExpandedNodeId Publication,
            string SourceThingId,
            string SourceFragment);

        /// <summary>
        /// Original UTF-8 bytes acquired from the indicated location.
        /// </summary>
        internal readonly record struct Representation(Uri Location, ByteString Bytes);

        /// <summary>
        /// Requires the original projected source and compares the facts carried into the resolved field.
        /// </summary>
        private static void VerifySource(
            JsonElement view, JsonElement field, JsonElement source, Selection selection,
            OpenUsdCyclicNativeDeclaration.Field native)
        {
            JsonElement link = SelectLink(view, "uav:resolvedSource");
            string sourceLocation = selection.Source.Location.OriginalString;
            string digest = "sha-256:" + selection.Source.Sha256;
            if (Text(link, "href") != sourceLocation ||
                !string.Equals(Text(link, "uav:sourceDigest"), digest, StringComparison.OrdinalIgnoreCase) ||
                Text(source, "id") != selection.SourceThingId ||
                !WotDocument.TryEvaluatePointer(
                    source, selection.SourceFragment.Substring(1), out JsonElement property) ||
                !ExpandedNodeId.TryParse(Text(property, "uav:id") ?? string.Empty, out ExpandedNodeId variable) ||
                variable != native.Variable || Property(property, "readOnly").ValueKind != JsonValueKind.True ||
                !NodeId.TryParse(Text(property, "uav:dataTypeId") ?? string.Empty, out NodeId dataType) ||
                dataType != native.DataType || Text(property, "type") != "number" ||
                Text(field, "type") != "number")
            {
                throw new InvalidOperationException("The view does not preserve the exact pinned source declaration.");
            }

            if (!HasSceneLiterals(property) || !HasSceneLiterals(field))
            {
                throw new InvalidOperationException(
                    "The field does not preserve the original live Double Scene literals.");
            }
        }

        /// <summary>
        /// Matches the exact absolute predicate names and typed values for this supported specimen.
        /// </summary>
        private static bool HasSceneLiterals(JsonElement value)
        {
            JsonElement usdType = Property(value, "http://opcfoundation.org/UA/OpenUSD/Scene/UsdTypeName");
            JsonElement isLive = Property(value, "http://opcfoundation.org/UA/OpenUSD/Scene/IsLive");
            return Text(usdType, "@type") == "http://www.w3.org/2001/XMLSchema#string" &&
                Text(usdType, "@value") == "double" &&
                Text(isLive, "@type") == "http://www.w3.org/2001/XMLSchema#boolean" &&
                Property(isLive, "@value").ValueKind == JsonValueKind.True;
        }

        /// <summary>
        /// Selects the unique link of the requested relation without falling back to another source.
        /// </summary>
        private static JsonElement SelectLink(JsonElement document, string relation)
        {
            JsonElement selected = default;
            JsonElement links = Property(document, "links");
            if (links.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement link in links.EnumerateArray())
                {
                    if (Text(link, "rel") == relation)
                    {
                        if (selected.ValueKind != JsonValueKind.Undefined)
                        {
                            throw new InvalidOperationException("The view has multiple resolved source links.");
                        }
                        selected = link;
                    }
                }
            }
            return selected;
        }

        private static JsonDocument OpenExact(DocumentPin pin, Representation supplied)
        {
            if (pin?.Location is not { IsAbsoluteUri: true } ||
                supplied.Location?.OriginalString != pin.Location.OriginalString ||
                supplied.Bytes.IsEmpty || supplied.Bytes.Length > new WotResolverOptions().MaxDocumentBytes)
            {
                throw new InvalidOperationException("The exact processing document location or bytes are unavailable.");
            }

            byte[] owned = supplied.Bytes.ToArray();
            string digest = CoreUtils.ToHexString(SHA256.HashData(owned));
            if (!string.Equals(pin.Sha256, digest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The original processing document bytes do not match the SHA-256 pin.");
            }
            return JsonDocument.Parse(owned, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }

        private static JsonElement SelectEntry(JsonElement entries, string entryClass)
        {
            JsonElement selected = default;
            if (entries.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty item in entries.EnumerateObject())
                {
                    if (Text(item.Value, "class") == entryClass)
                    {
                        if (selected.ValueKind != JsonValueKind.Undefined)
                        {
                            throw new InvalidOperationException($"The Descriptor has ambiguous {entryClass} entries.");
                        }
                        selected = item.Value;
                    }
                }
            }
            return selected;
        }

        private static bool MatchesWriter(
            JsonElement value, string key, OpenUsdCyclicNativeDeclaration.Field native)
        {
            JsonElement writerId = Property(value, key);
            return writerId.ValueKind == JsonValueKind.Number && writerId.TryGetUInt16(out ushort id) &&
                id == native.Writer.DataSetWriterId;
        }

        private static JsonElement OnlyNamedProperty(JsonElement value, string name)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var members = value.EnumerateObject();
                if (members.MoveNext() && members.Current.NameEquals(name))
                {
                    JsonElement member = members.Current.Value;
                    if (!members.MoveNext())
                    {
                        return member;
                    }
                }
            }
            return default;
        }

        private static JsonElement OnlyArrayItem(JsonElement value)
        {
            return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1 ? value[0] : default;
        }

        private static JsonElement Property(JsonElement value, string name)
        {
            return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property)
                ? property
                : default;
        }

        private static string? Text(JsonElement value, string name)
        {
            return StringValue(Property(value, name));
        }

        private static string? ArrayText(JsonElement value)
        {
            return StringValue(OnlyArrayItem(value));
        }

        private static string? StringValue(JsonElement value)
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
    }
}
