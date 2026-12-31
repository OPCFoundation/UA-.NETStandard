// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.ISA95.Wot;
using Opc.Ua.Wot;
using static Opc.Ua.ISA95.Wot.Isa95WotContext;

namespace Opc.Ua.ISA95.Server.Wot
{
    internal sealed partial class Isa95WotConversion
    {
        private async ValueTask CreatePropertiesAsync(
            List<Isa95WotRequest> requests,
            ILookup<string, Isa95WotReference> incoming,
            CancellationToken ct)
        {
            var declarations = new Dictionary<(string Owner, QualifiedName Name), Constant>();
            foreach (Isa95WotRequest request in requests)
            {
                foreach (KeyValuePair<string, string> property in request.Properties)
                {
                    if (property.Value is "EquipmentProperty" or "PhysicalAssetProperty")
                    {
                        throw new FormatException(
                            $"{request.Subject}: '{property.Key}' requires a unique readable source Variable.");
                    }
                    WotDocument document = request.Source.Document;
                    JsonElement schema = document.Properties[property.Key];
                    QualifiedName name = Read(schema, "uav:browseName") is string authored
                        ? BrowseName(authored, new Isa95WotContext(document, schema))
                        : new QualifiedName(property.Key, m_index);
                    Constant declaration;
                    try
                    {
                        declaration = ReadConstant(document, schema, name);
                    }
                    catch (Exception error) when (error is FormatException or InvalidOperationException or
                        OverflowException or KeyNotFoundException)
                    {
                        throw new FormatException($"{request.Subject}: invalid '{name}': {error.Message}", error);
                    }
                    Merge(request.Subject, name, declaration);
                    foreach (Isa95WotReference edge in incoming[request.Subject])
                    {
                        if (edge.ReferenceTypeId == ReferenceTypeIds.DefinedByPhysicalAssetClass)
                        {
                            CheckAssetProperty(edge.Source);
                        }
                        if (edge.ReferenceTypeId == ReferenceTypeIds.DefinedByEquipmentClass)
                        {
                            Merge(edge.Source, name, declaration with { Identity = null });
                        }
                    }
                }
            }
            foreach (KeyValuePair<(string Owner, QualifiedName Name), Constant> item in declarations)
            {
                (string iri, QualifiedName name) = item.Key;
                BaseObjectState owner = m_objects[iri];
                Constant constant = item.Value;
                if (owner.FindChildWithQualifiedName(m_context, name) != null)
                {
                    throw new FormatException($"{iri}: conflicting property occurrence '{name}'.");
                }
                m_pendingName = name;
                m_pendingId = Allocate(constant.Identity, name, owner.BrowseName);
                BaseVariableState variable = owner is ISA95ClassState category
                    ? await m_builder.AddClassPropertyAsync(
                        category, name.Name!, constant.Value, constant.DataType, ct).ConfigureAwait(false)
                    : await m_builder.AddPropertyAsync(
                        (EquipmentState)owner, name.Name!, constant.Value, constant.DataType, ct)
                        .ConfigureAwait(false);
                variable.DisplayName = constant.Display;
                variable.Description = constant.Description;
                variable.ValueRank = ValueRanks.Scalar;
                variable.AccessLevel = AccessLevels.CurrentRead;
                variable.UserAccessLevel = AccessLevels.CurrentRead;
                variable.StatusCode = StatusCodes.Good;
                if (constant.Units != null || constant.Symbol != null)
                {
                    Units? units = constant.Units;
                    var information = new EUInformation
                    {
                        DisplayName = new LocalizedText(units?.Display ?? constant.Symbol),
                        Description = units?.Description == null ? default : new LocalizedText(units.Description)
                    };
                    if (units != null)
                    {
                        information.NamespaceUri = units.NamespaceUri;
                        information.UnitId = units.Id;
                    }
                    var unitName = new QualifiedName(Ua.BrowseNames.EngineeringUnits);
                    variable.AddChild(new PropertyState(variable)
                    {
                        BrowseName = unitName,
                        DisplayName = new LocalizedText(unitName.Name),
                        NodeId = Allocate(null, unitName, owner.BrowseName, name),
                        DataType = Ua.DataTypeIds.EUInformation,
                        TypeDefinitionId = Ua.VariableTypeIds.PropertyType,
                        ReferenceTypeId = Ua.ReferenceTypeIds.HasProperty,
                        ValueRank = ValueRanks.Scalar,
                        AccessLevel = AccessLevels.CurrentRead,
                        UserAccessLevel = AccessLevels.CurrentRead,
                        Value = Variant.FromStructure(information),
                        StatusCode = StatusCodes.Good
                    });
                }
            }

            void Merge(string iri, QualifiedName name, Constant declaration)
            {
                if (declarations.TryGetValue((iri, name), out Constant? existing) && existing != declaration)
                {
                    throw new FormatException($"{iri}: conflicting declarations for '{name}'.");
                }
                declarations[(iri, name)] = declaration;
            }
        }

        private Constant ReadConstant(WotDocument document, JsonElement schema, QualifiedName name)
        {
            WotPayloadSchema payload = WotNodeSetConverter.CapturePayloadSchema(
                document, WotAffordanceKind.Property, schema);
            if (payload.Diagnostics.Contains(d => d.Severity == WotDiagnosticSeverity.Error) ||
                !payload.TryGetTypeBinding(string.Empty, out WotPayloadTypeBinding? binding) ||
                binding.TypeInfo.ValueRank != ValueRanks.Scalar ||
                schema.TryGetProperty("uav:arrayDimensions", out _) ||
                schema.TryGetProperty("properties", out _) ||
                Resolve(binding.DataTypeId).IsNull)
            {
                throw new FormatException("A concrete scalar DataType and compatible rank are required.");
            }
            JsonElement value = schema.GetProperty("const");
            Variant typed = binding.TypeInfo.BuiltInType switch
            {
                BuiltInType.Double => Variant.From(value.GetDouble()),
                BuiltInType.Float => Variant.From(value.GetSingle()),
                BuiltInType.Byte => Variant.From(value.GetByte()),
                BuiltInType.SByte => Variant.From(value.GetSByte()),
                BuiltInType.UInt16 => Variant.From(value.GetUInt16()),
                BuiltInType.Int16 => Variant.From(value.GetInt16()),
                BuiltInType.UInt32 => Variant.From(value.GetUInt32()),
                BuiltInType.Int32 => Variant.From(value.GetInt32()),
                BuiltInType.UInt64 => Variant.From(value.GetUInt64()),
                BuiltInType.Int64 => Variant.From(value.GetInt64()),
                BuiltInType.Boolean => Variant.From(value.GetBoolean()),
                BuiltInType.String => Variant.From(value.GetString()!),
                _ => throw new FormatException($"Unsupported constant DataType '{binding.DataTypeId}'.")
            };
            Units? units = null;
            if (schema.TryGetProperty("uav:engineeringUnits", out JsonElement metadata))
            {
                units = new Units(
                    Text(metadata.GetProperty("namespaceUri")), metadata.GetProperty("unitId").GetInt32(),
                    Text(metadata.GetProperty("displayName")), Read(metadata, "description"));
            }
            string? description = Read(schema, "description");
            return new Constant(
                Read(schema, "uav:id"), Resolve(binding.DataTypeId), typed,
                new LocalizedText(Read(schema, "title") ?? name.Name),
                description == null ? default : new LocalizedText(description), Read(schema, "unit"), units);
        }

        private sealed record Constant(
            string? Identity,
            NodeId DataType,
            Variant Value,
            LocalizedText Display,
            LocalizedText Description,
            string? Symbol,
            Units? Units);

        private sealed record Units(string NamespaceUri, int Id, string Display, string? Description);
    }
}
