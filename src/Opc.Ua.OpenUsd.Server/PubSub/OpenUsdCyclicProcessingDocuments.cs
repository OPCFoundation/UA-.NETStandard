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
    /// This helper does not retrieve assets, resolve prim existence or validate a payload.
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
            if (native.Id == Uuid.Empty ||
                native.BuiltInType != BuiltInType.Double ||
                native.Variable.IsNull ||
                selection.Publication.IsNull ||
                string.IsNullOrEmpty(selection.CloudEventType) ||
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
            JsonElement descriptions = Property(root, "thingdescription");
            JsonElement description = SelectSoleEntry(descriptions);
            JsonElement writer = Property(root, "opcua");
            string publisher = $"{native.Writer.PublisherId.Type}:{native.Writer.PublisherId}";
            if (selection.DescribedBy != selection.Descriptor.Location.OriginalString ||
                selection.DataSchema != selection.Schema.Location.OriginalString ||
                Text(description, "url") != selection.View.Location.OriginalString ||
                Text(description, "affordanceselector") != selection.Affordance ||
                Text(writer, "opcuapublisherid") != publisher ||
                !MatchesWriter(writer, "opcuadatasetwriterid", native))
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
            if (ArrayText(Property(affordance, "@type")) != "wot:dataSet" ||
                ArrayText(Property(affordance, "wot:cloudEventTypes")) != selection.CloudEventType ||
                Property(affordance, "readOnly").ValueKind != JsonValueKind.True ||
                !MatchesWriter(form, "uav:dataSetWriterId", native) ||
                Text(form, "uav:messageSchema") != selection.Schema.Location.OriginalString ||
                Text(form, "uav:headerLayoutUri") != "http://opcfoundation.org/UA/PubSub-Layouts/JSON-Minimal" ||
                Text(form, "uav:fieldEncoding") != "RawData" ||
                Text(form, "contentType") != "application/json" ||
                ArrayText(Property(form, "op")) != "observeproperty")
            {
                throw new InvalidOperationException("The resolved TD has no exact cyclic JSON-Minimal form.");
            }

            JsonElement field = OnlyNamedProperty(Property(affordance, "properties"), native.Name);
            JsonElement member = Property(field, "uav:publicationMember");
            string? from = Text(field, "wot:resolvedFrom");
            if (ArrayText(Property(affordance, "uav:fieldOrder")) != native.Name ||
                !NodeId.TryParse(Text(field, "uav:dataTypeId") ?? string.Empty, out NodeId dataType) ||
                dataType != native.DataType ||
                !ExpandedNodeId.TryParse(Text(member, "publication") ?? string.Empty, out ExpandedNodeId publication) ||
                publication != selection.Publication ||
                !ExpandedNodeId.TryParse(Text(member, "sourceNode") ?? string.Empty, out ExpandedNodeId variable) ||
                variable != native.Variable ||
                !Guid.TryParseExact(Text(member, "dataSetFieldId"), "D", out Guid fieldId) ||
                new Uuid(fieldId) != native.Id ||
                from != selection.Source.Location.OriginalString +
                    selection.SourceFragment)
            {
                throw new InvalidOperationException(
                    "The resolved field does not match the selected native declaration.");
            }
            VerifySource(td, field, sourceDocument.RootElement, selection, native);
            if (selection.Asset is { } expected)
            {
                VerifyAsset(Property(root, "usdasset"), expected, native.Name, field);
            }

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
            "c20a51ec2cac97f71e7024294e335587203e193f",
            "07c3c06a77b0f598d3cd5dcb1384350a64fc63f4",
            "96fc3388c62bf6d165a49ffda46b7a82fa46fe14",
            "71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089",
            "81a8b5152624766aef56264dcdc5a570ca55c333",
            "b9a231e3d7018e64ddc4959694f7959f427dcd16");

        /// <summary>
        /// Explicit Binding, WoT and CloudEvents editions, not inferred from JSON shape.
        /// </summary>
        internal readonly record struct Edition(
            string Binding,
            string DescriptorMapping,
            string Wot,
            string Descriptor,
            string OpenUsdExtension,
            string Registry);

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
            string DescribedBy,
            string DataSchema,
            string CloudEventType,
            string ThingId,
            string ThingVersion,
            string Affordance,
            ExpandedNodeId Publication,
            string SourceThingId,
            string SourceFragment,
            AssetSelection? Asset);

        /// <summary>
        /// One required field association supplied by the deployment. The caller must verify
        /// the stage is composed from this available asset and that the target prim exists.
        /// A null name requires a single entry, not a choice based on its URL.
        /// </summary>
        internal sealed record AssetSelection(
            string? Name,
            Uri Location,
            string OriginServerUri,
            string TargetStage,
            string TargetPrimPath);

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
            JsonElement link = SelectLink(view, "wot:resolvedSource");
            string sourceLocation = selection.Source.Location.OriginalString;
            string digest = "sha-256:" + selection.Source.Sha256;
            if (Text(link, "href") != sourceLocation ||
                !string.Equals(Text(link, "wot:sourceDigest"), digest, StringComparison.OrdinalIgnoreCase) ||
                Text(source, "id") != selection.SourceThingId ||
                !WotDocument.TryEvaluatePointer(
                    source, selection.SourceFragment.Substring(1), out JsonElement property) ||
                !ExpandedNodeId.TryParse(Text(property, "uav:id") ?? string.Empty, out ExpandedNodeId variable) ||
                variable != native.Variable ||
                Property(property, "readOnly").ValueKind != JsonValueKind.True ||
                !NodeId.TryParse(Text(property, "uav:dataTypeId") ?? string.Empty, out NodeId dataType) ||
                dataType != native.DataType ||
                Text(property, "type") != "number" ||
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
                supplied.Bytes.IsEmpty ||
                supplied.Bytes.Length > new WotResolverOptions().MaxDocumentBytes)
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

        private static JsonElement SelectSoleEntry(JsonElement entries)
        {
            if (entries.ValueKind == JsonValueKind.Object)
            {
                JsonElement.ObjectEnumerator members = entries.EnumerateObject();
                if (members.MoveNext() && members.Current.Name.Length > 0)
                {
                    JsonElement value = members.Current.Value;
                    if (!members.MoveNext())
                    {
                        return value;
                    }
                }
            }
            return default;
        }

        /// <summary>
        /// Checks an explicit single-field mapping against the supplied stage and target,
        /// independently of document order or the CloudEvents subject.
        /// </summary>
        internal static void VerifyAsset(
            JsonElement assets,
            AssetSelection selection,
            string fieldName,
            JsonElement field)
        {
            JsonElement asset = selection.Name == null ? SelectSoleEntry(assets) : Property(assets, selection.Name);
            if (selection.Name is { Length: 0 } ||
                selection.Location is not { IsAbsoluteUri: true } url ||
                url.Scheme is not ("https" or "http") ||
                url.Host.Length == 0 ||
                url.Fragment.Length != 0 ||
                !url.IsWellFormedOriginalString() ||
                Text(asset, "url") != url.OriginalString)
            {
                throw new InvalidOperationException("The required USD asset is missing, ambiguous or invalid.");
            }
            string? anchor = Text(asset, "primpath");
            JsonElement mapping = OnlyArrayItem(Property(asset, "fieldmappings"));
            string? descendant = Text(mapping, "prim");
            string pointer = "/" +
                fieldName.Replace("~", "~0", StringComparison.Ordinal)
                    .Replace("/", "~1", StringComparison.Ordinal);
            if (Text(mapping, "field") != pointer ||
                anchor is not { Length: > 1 } ||
                anchor[0] != '/' ||
                descendant is not { Length: > 0 } ||
                descendant[0] == '/' ||
                anchor + "/" + descendant != selection.TargetPrimPath ||
                selection.TargetPrimPath.Contains("//", StringComparison.Ordinal) ||
                selection.TargetPrimPath.IndexOfAny(['.', '{', '}', '[', ']']) >= 0 ||
                Text(Property(field, "pubsub:OriginServerUri"), "@id") != selection.OriginServerUri ||
                Text(Property(field, "pubsub:TargetStage"), "@id") != selection.TargetStage ||
                Text(Property(field, "pubsub:TargetPrimPath"), "@value") != selection.TargetPrimPath)
            {
                throw new InvalidOperationException("The USD asset field mapping disagrees with the stage target.");
            }
        }

        private static bool MatchesWriter(
            JsonElement value, string key, OpenUsdCyclicNativeDeclaration.Field native)
        {
            JsonElement writerId = Property(value, key);
            return writerId.ValueKind == JsonValueKind.Number &&
                writerId.TryGetUInt16(out ushort id) &&
                id == native.Writer.DataSetWriterId;
        }

        private static JsonElement OnlyNamedProperty(JsonElement value, string name)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                JsonElement.ObjectEnumerator members = value.EnumerateObject();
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
