// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using Opc.Ua.Schema.Model;
using Opc.Ua.Types;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Generates data type model classes
    /// </summary>
    internal sealed class DataTypeGenerator : IGenerator
    {
        public DataTypeGenerator(IGeneratorContext context)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_messageContext = ServiceMessageContext.CreateEmpty(context.Telemetry);
            m_logger = context.Telemetry.CreateLogger<DataTypeGenerator>();
        }

        /// <inheritdoc/>
        public IEnumerable<Resource> Emit()
        {
            List<DataTypeDesign> datatypes = GetDataTypes();
            if (datatypes.Count == 0)
            {
                return [];
            }
            string nsPrefix = m_context.ModelDesign.TargetNamespace.Prefix;
            string fileName = Path.Combine(m_context.OutputFolder, CoreUtils.Format(
                "{0}.DataTypes.g.cs",
                nsPrefix));
            using TextWriter writer = m_context.FileSystem.CreateTextWriter(fileName);

            using var templateWriter = new TemplateWriter(writer);
            var template = new Template(templateWriter, DataTypeTemplates.File);
            template.AddReplacement(
                Tokens.NamespacePrefix,
                nsPrefix);
            template.AddReplacement(
                Tokens.Namespace,
                nsPrefix.Replace(".", string.Empty, StringComparison.Ordinal));
            template.AddReplacement(
                Tokens.NamespaceUri,
                m_context.ModelDesign.Namespaces.GetConstantSymbolForNamespace(
                    m_context.ModelDesign.TargetNamespace.Value));
            template.AddReplacement(
                Tokens.ListOfTypes,
                datatypes,
                LoadTemplate_ListOfTypes,
                WriteTemplate_ListOfTypes);
            template.AddReplacement(
                Tokens.EncodeableValueContainers,
                DataTypeTemplates.EncodeableValueContainer,
                datatypes.Where(t =>
                    t.BasicDataType == BasicDataType.UserDefined && !t.IsPartOfOpcUaTypesLibrary()),
                WriteEncodeableValueContainer);
            template.AddReplacement(
                Tokens.ListOfPooledExtensions,
                datatypes,
                LoadTemplate_ListOfPooledExtensions,
                WriteTemplate_ListOfTypes);
            template.AddReplacement(
                Tokens.ListOfDataTypeDefinitions,
                datatypes,
                LoadTemplate_ListOfDataTypeDefinitions,
                WriteTemplate_ListOfDataTypeDefinitions);
            template.AddReplacement(
                Tokens.ListOfTypeActivators,
                datatypes,
                LoadTemplate_ListOfActivatorClasses,
                WriteTemplate_ListOfDataTypeActivators);
            template.AddReplacement(
                Tokens.ListOfActivatorRegistrations,
                datatypes,
                LoadTemplate_ListOfActivatorRegistrations,
                WriteTemplate_ListOfDataTypeActivators);
            template.Render();

            Resource? initializers = EmbedInitializers();
            if (initializers != null)
            {
                return [fileName.AsTextFileResource(), initializers];
            }
            return [fileName.AsTextFileResource()];
        }

        /// <summary>
        /// Disambiguates the traversal helper, leaving authored property and wire names intact.
        /// </summary>
        internal static string GetEncodeableValueVisitorName(string className, Func<string, bool> isTaken)
        {
            string name = $"Visit{className}Fields";
            while (isTaken(name))
            {
                name += "_";
            }
            return name;
        }

        /// <summary>
        /// Emits the same typed visit for model-design and source-annotated fields.
        /// The element callback does not capture the visitor or the container.
        /// </summary>
        internal static void WriteEncodeableValue(
            ITemplateWriter writer,
            string kind,
            string wireName,
            string member,
            bool isArray,
            bool isMatrix,
            string? condition = null)
        {
            const string helper = "global::Opc.Ua.EncodeableTraversal";
            string target = $"this.{member}";
            string expression;
            if (isArray || isMatrix)
            {
                string method = isArray ? "VisitArray" : "VisitMatrix";
                string callback = kind == "Encodeable"
                    ? $"{helper}.VisitEncodeable(v, name, item)"
                    : $"v.Visit{kind}(name, item)";
                expression = $"{helper}.{method}(visitor, {wireName}, {target}, (v, name, item) => {callback})";
            }
            else
            {
                expression = kind == "Encodeable"
                    ? $"{helper}.VisitEncodeable(visitor, {wireName}, {target})"
                    : $"visitor.Visit{kind}({wireName}, {target})";
            }

            if (condition is null)
            {
                writer.WriteLine($"{target} = {expression};");
                return;
            }
            writer.WriteLine($"if ({condition})");
            writer.WriteLine("{");
            writer.WriteLine($"    {target} = {expression};");
            writer.WriteLine("}");
        }

        private TemplateString? LoadTemplate_ListOfActivatorClasses(ILoadContext context)
        {
            if (context.Target is not DataTypeDesign datatype)
            {
                return null;
            }
            if (datatype.BasicDataType == BasicDataType.UserDefined &&
                datatype.IsStructure &&
                !datatype.IsAbstract)
            {
                // Types that live in the Opc.Ua.Types library don't get
                // the IPooledEncodeable partial emitted (they're not
                // generated in this assembly) so they can't satisfy the
                // PooledEncodeableType<T> constraint. Use the plain
                // EncodeableType<T> for them.
                // Value types are copied, not pooled.
                return datatype.IsPartOfOpcUaTypesLibrary() || datatype.IsValueType
                    ? DataTypeTemplates.StructureActivatorClassWithDefinition
                    : DataTypeTemplates.PooledStructureActivatorClassWithDefinition;
            }
            if (datatype.BasicDataType == BasicDataType.Enumeration &&
                datatype.IsEnumeration &&
                !datatype.IsOptionSet)
            {
                return DataTypeTemplates.EnumerationActivatorClassWithDefinition;
            }
            return null;
        }

        /// <summary>
        /// Selector for the supplemental <c>partial class</c> body that
        /// implements <see cref="IPooledEncodeable"/> on concrete
        /// structure types. All concrete non-abstract structures are
        /// poolable — this includes service request/response types and
        /// notification payload types.
        /// </summary>
        private TemplateString? LoadTemplate_ListOfPooledExtensions(ILoadContext context)
        {
            if (context.Target is not DataTypeDesign datatype ||
                datatype.IsPartOfOpcUaTypesLibrary() ||
                datatype.IsValueType)
            {
                return null;
            }
            if (datatype.BasicDataType == BasicDataType.UserDefined &&
                datatype.IsStructure &&
                !datatype.IsAbstract)
            {
                DataTypeDesign? poolableBase = GetPoolableBase(datatype);
                if (poolableBase == null)
                {
                    return DataTypeTemplates.PooledExtensionClass;
                }
                // Only a base generated in this compilation is known to have
                // the overridable ResetForReuse(); a base from another model
                // may come from an assembly built by an older generator.
                return IsGeneratedInThisModel(poolableBase)
                    ? DataTypeTemplates.DerivedPooledExtensionClass
                    : DataTypeTemplates.ForeignDerivedPooledExtensionClass;
            }
            return null;
        }

        /// <summary>
        /// True if the data type is declared by the target model, i.e. its
        /// class is generated in this compilation.
        /// </summary>
        private bool IsGeneratedInThisModel(DataTypeDesign dataType)
        {
            return string.Equals(
                dataType.SymbolicId?.Namespace,
                m_context.ModelDesign.TargetNamespace?.Value,
                StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns the nearest ancestor that is a concrete generated
        /// structure (not in the Opc.Ua.Types library) and therefore has a
        /// pooled extension of its own - meaning the sentinel field,
        /// <c>Reuse()</c> and <c>ClearPooledSentinel()</c> are inherited
        /// from that base and the derived type must use <c>new</c> to hide
        /// them - or <c>null</c> if there is none.
        /// </summary>
        private static DataTypeDesign? GetPoolableBase(DataTypeDesign datatype)
        {
            var current = datatype.BaseTypeNode as DataTypeDesign;
            while (current is not null)
            {
                if (current.BasicDataType == BasicDataType.Structure)
                {
                    return null;
                }
                if (current.BasicDataType == BasicDataType.UserDefined &&
                    current.IsStructure &&
                    !current.IsAbstract &&
                    !current.IsPartOfOpcUaTypesLibrary())
                {
                    return current;
                }

                current = current.BaseTypeNode as DataTypeDesign;
            }
            return null;
        }

        private TemplateString? LoadTemplate_ListOfActivatorRegistrations(ILoadContext context)
        {
            if (context.Target is not DataTypeDesign datatype)
            {
                return null;
            }
            if (datatype.BasicDataType == BasicDataType.UserDefined &&
                datatype.IsStructure &&
                !datatype.IsAbstract)
            {
                return DataTypeTemplates.StructureActivatorRegistration;
            }
            if (datatype.BasicDataType == BasicDataType.Enumeration &&
                datatype.IsEnumeration &&
                !datatype.IsOptionSet)
            {
                return DataTypeTemplates.EnumerationActivatorRegistration;
            }
            return null;
        }

        private bool WriteTemplate_ListOfDataTypeActivators(IWriteContext context)
        {
            if (context.Target is not DataTypeDesign dataType)
            {
                return false;
            }
            context.Template.AddReplacement(Tokens.ClassName, dataType.SymbolicName.Name);
            context.Template.AddBrowseNameReplacement(
                Tokens.BrowseName,
                Tokens.BrowseNameLiteral,
                dataType.SymbolicName.Name,
                m_logger);
            context.Template.AddReplacement(
                Tokens.XmlNamespaceUri,
                m_context.ModelDesign.Namespaces.GetConstantSymbolForNamespace(
                    dataType.SymbolicName.Namespace));
            AddEncodingIdReplacements(context, dataType);
            return context.Template.Render();
        }

        private TemplateString? LoadTemplate_ListOfDataTypeDefinitions(ILoadContext context)
        {
            if (context.Target is not DataTypeDesign datatype)
            {
                return null;
            }
            if (datatype.BasicDataType == BasicDataType.UserDefined &&
                datatype.IsStructure)
            {
                return DataTypeTemplates.StructureDefinition;
            }
            if (datatype.BasicDataType == BasicDataType.Enumeration &&
                datatype.IsEnumeration)
            {
                return DataTypeTemplates.EnumDefinition;
            }
            return null;
        }

        private bool WriteTemplate_ListOfDataTypeDefinitions(IWriteContext context)
        {
            if (context.Target is not DataTypeDesign dataType)
            {
                return false;
            }
            context.Template.AddBrowseNameReplacement(
                Tokens.BrowseName,
                Tokens.BrowseNameLiteral,
                dataType.SymbolicName.Name,
                m_logger);
            context.Template.AddReplacement(Tokens.ClassName, dataType.SymbolicName.Name);

            if (dataType.BasicDataType != BasicDataType.UserDefined)
            {
                // Enumeration definition
                context.Template.AddReplacement(
                    Tokens.IsOptionSet,
                    dataType.IsOptionSet);
                context.Template.AddReplacement(
                    Tokens.ListOfFields,
                    DataTypeTemplates.EnumField,
                    GetEnumDefinitionFields(dataType),
                    WriteTemplate_ListOfEnumDefinitionFields);
            }
            else
            {
                // Structure definition
                List<Parameter> fields = [];
                context.Template.AddReplacement(
                    Tokens.BaseType,
                    dataType.BaseTypeNode.GetNodeIdAsCode(
                        m_context.ModelDesign.Namespaces,
                        kNamespaceTableContextVariable));
                StructureType structureType = GetStructureDefinition(
                    dataType,
                    fields,
                    out int firstExplicitFieldIndex);
                context.Template.AddReplacement(
                    Tokens.FirstExplicitFieldIndex,
                    firstExplicitFieldIndex);
                context.Template.AddReplacement(
                    Tokens.StructureType,
                    structureType);
                context.Template.AddReplacement(
                    Tokens.ListOfFields,
                    DataTypeTemplates.StructureField,
                    fields.ToDictionary(f => f, _ => structureType),
                    WriteTemplate_ListOfStructureDefinitionFields);
            }
            return context.Template.Render();
        }

        /// <summary>
        /// Gets the fields of the definition of an enumeration. The fields of
        /// an OptionSet are its bits (OPC 10000-3 8.52): a zero ("no bits set")
        /// value names no bit and is left out.
        /// </summary>
        internal static Parameter[] GetEnumDefinitionFields(DataTypeDesign dataType)
        {
            return dataType.IsOptionSet
                ? [.. (dataType.Fields ?? []).Where(f => f.TryGetOptionSetBit(out _))]
                : dataType.Fields ?? [];
        }

        /// <summary>
        /// Gets the value of a field of the definition of an enumeration.
        /// </summary>
        internal static long GetEnumDefinitionValue(DataTypeDesign dataType, Parameter field)
        {
            if (!dataType.IsOptionSet)
            {
                return (long)field.Identifier;
            }

            // The EnumField value of an OptionSet is the bit position
            // (OPC 10000-3 8.52). The identifier is the single-bit mask
            // (the validator rejects others) which, for a UInt64 based
            // OptionSet, can use bit 63 and, for a subtype of the
            // OptionSet structure, any bit (kept as the explicit bit
            // position beyond what the decimal mask holds) - so the
            // position is never derived through a long.
            field.TryGetOptionSetBit(out int bit);
            return bit;
        }

        /// <summary>
        /// Collects the fields of the definition of a structure, inherited
        /// ones first, and gets its kind.
        /// </summary>
        internal static StructureType GetStructureDefinition(
            DataTypeDesign dataType,
            List<Parameter> fields,
            out int firstExplicitFieldIndex)
        {
            firstExplicitFieldIndex = CollectStructureDefinitionFields(dataType, fields);

            // The kind is a property of the whole encoding, inherited
            // fields included: the base Encode writes an inherited
            // AllowSubTypes field as an ExtensionObject and an inherited
            // optional field under the encoding mask. No StructureType
            // expresses optional and subtyped fields together, the
            // validator rejects that (OPC 10000-6 F.13). IsOptional is
            // ignored for a union (OPC 10000-3 8.51), which is encoded
            // with a switch field, never an encoding mask.
            StructureType structureType = dataType.IsUnion
                ? StructureType.Union
                : StructureType.Structure;
            if (!dataType.IsUnion && fields.Any(f => f.IsOptional))
            {
                structureType = StructureType.StructureWithOptionalFields;
            }
            else if (fields.Any(f => f.AllowSubTypes))
            {
                structureType = dataType.IsUnion
                    ? StructureType.UnionWithSubtypedValues
                    : StructureType.StructureWithSubtypedValues;
            }
            return structureType;

            static int CollectStructureDefinitionFields(
                DataTypeDesign dataType,
                List<Parameter> fields)
            {
                if (dataType == null)
                {
                    return fields.Count;
                }

                // Always walk the base chain first: a type in the chain
                // without own fields still inherits (and encodes) all
                // fields of its ancestors.
                if (dataType.BaseTypeNode is DataTypeDesign baseType)
                {
                    CollectStructureDefinitionFields(baseType, fields);
                }

                int start = fields.Count;
                fields.AddRange(dataType.Fields ?? []);
                return start;
            }
        }

        /// <summary>
        /// Gets the value of the IsOptional field of a structure field, which
        /// depends on the kind of the structure.
        /// </summary>
        internal static bool IsOptionalInDefinition(Parameter field, StructureType structureType)
        {
            return structureType switch
            {
                StructureType.StructureWithOptionalFields => field.IsOptional,
                StructureType.StructureWithSubtypedValues or
                StructureType.UnionWithSubtypedValues => field.AllowSubTypes,
                _ => false
            };
        }

        /// <summary>
        /// Gets the data type of a structure field in the definition.
        /// </summary>
        internal static DataTypeDesign? GetDefinitionDataType(IModelDesign modelDesign, Parameter field)
        {
            if (IsEncodedAsVariant(field))
            {
                return modelDesign.FindNode<DataTypeDesign>(
                    new XmlQualifiedName("BaseDataType", Namespaces.OpcUa),
                    field.Name,
                    "DataType");
            }
            return modelDesign.UseAllowSubtypes
                ? field.DataTypeNode
                : modelDesign.FindNode<DataTypeDesign>(field.DataType, field.Name, "DataType");
        }

        private bool WriteTemplate_ListOfEnumDefinitionFields(IWriteContext context)
        {
            if (context.Target is not Parameter field ||
                field.Parent is not DataTypeDesign dataType)
            {
                return false;
            }

            context.Template.AddReplacement(
                Tokens.ValueCode,
                GetEnumDefinitionValue(dataType, field));
            context.Template.AddReplacement(
                Tokens.FieldName,
                field.Name.AsStringLiteral());
            context.Template.AddReplacement(
                Tokens.DisplayName,
                field.Name.GetLocalizedTextAsCode());
            context.Template.AddReplacement(
                Tokens.Description,
                field.Description.GetLocalizedTextAsCode(true));
            return context.Template.Render();
        }

        private bool WriteTemplate_ListOfStructureDefinitionFields(IWriteContext context)
        {
            if (context.Target is not KeyValuePair<Parameter, StructureType> kvp)
            {
                return false;
            }
            StructureType structureType = kvp.Value;
            Parameter field = kvp.Key;

            context.Template.AddReplacement(
                Tokens.FieldName,
                field.Name.AsStringLiteral());
            context.Template.AddReplacement(
                Tokens.DataType,
                GetDefinitionDataType(m_context.ModelDesign, field).GetNodeIdAsCode(
                    m_context.ModelDesign.Namespaces,
                    kNamespaceTableContextVariable));
            if (IsEncodedAsVariant(field))
            {
                // Encode writes the field as a Variant (and the dictionary
                // declares ua:Variant). A StructureField ValueRank is -1 or
                // >= 1 (OPC 10000-3 8.51), so -2/-3 cannot be published:
                // describe the field as it is written, a scalar Variant.
                context.Template.AddReplacement(
                    Tokens.ValueRank,
                    "global::Opc.Ua.ValueRanks.Scalar");
                context.Template.AddReplacement(
                    Tokens.ArrayDimensions,
                    "default");
            }
            else
            {
                // Never ValueRank 0 (OneOrMoreDimensions) for a StructureField
                // (OPC 10000-3 8.51).
                string arrayDimensions = field.GetStructureFieldArrayDimensions();
                context.Template.AddReplacement(
                    Tokens.ValueRank,
                    field.ValueRank.GetValueRankAsCode(arrayDimensions));
                context.Template.AddReplacement(
                    Tokens.ArrayDimensions,
                    field.ValueRank.GetArrayDimensionsAsCode(arrayDimensions) ?? "default");
            }
            context.Template.AddReplacement(
                Tokens.IsOptional,
                IsOptionalInDefinition(field, structureType));
            context.Template.AddReplacement(
                Tokens.Description,
                field.Description.GetLocalizedTextAsCode(true));
            return context.Template.Render();
        }

        /// <summary>
        /// True if the generated Encode writes the field as a Variant because
        /// its ValueRank is neither scalar, array nor an inline matrix
        /// (ScalarOrArray, ScalarOrOneDimension, Any, or a multi-dimensional
        /// field whose data type has no matrix form).
        /// </summary>
        internal static bool IsEncodedAsVariant(Parameter field)
        {
            return field.ValueRank switch
            {
                ValueRank.Scalar or ValueRank.Array => false,
                ValueRank.OneOrMoreDimensions => !field.DataTypeNode!.SupportsMatrixOf(),
                _ => true
            };
        }

        private TemplateString? LoadTemplate_ListOfTypes(ILoadContext context)
        {
            if (context.Target is not DataTypeDesign datatype ||
                datatype.IsPartOfOpcUaTypesLibrary())
            {
                return null;
            }

            switch (datatype.BasicDataType)
            {
                case BasicDataType.Structure:
                    return null;
                case BasicDataType.UserDefined:
                    if (datatype.IsUnion)
                    {
                        return DataTypeTemplates.UnionClass;
                    }
                    if (datatype.IsValueType)
                    {
                        return DataTypeTemplates.ValueTypeStruct;
                    }
                    if (datatype.HasFields && datatype.Fields.Any(x => x.IsOptional))
                    {
                        if (datatype.IsDerivedDataType())
                        {
                            return DataTypeTemplates.DerivedClassWithOptionalFields;
                        }

                        return DataTypeTemplates.ClassWithOptionalFields;
                    }

                    if (!datatype.IsDerivedDataType())
                    {
                        return DataTypeTemplates.Class;
                    }

                    return DataTypeTemplates.DerivedClass;
                case BasicDataType.Enumeration:
                    var baseType = datatype.BaseTypeNode as DataTypeDesign;

                    if (baseType?.SymbolicId ==
                        new XmlQualifiedName("OptionSet", Namespaces.OpcUa))
                    {
                        return DataTypeTemplates.DerivedClass;
                    }

                    return DataTypeTemplates.Enumeration;
                default:
                    if (datatype.IsOptionSet)
                    {
                        return DataTypeTemplates.Enumeration;
                    }
                    return null;
            }
        }

        private bool WriteTemplate_ListOfTypes(IWriteContext context)
        {
            if (context.Target is not DataTypeDesign dataType)
            {
                return false;
            }
            context.Template.AddReplacement(
                Tokens.ExtraInterfaces,
                dataType.Service == null ?
                    string.Empty :
                    dataType.IsServiceResponse ?
                        "global::Opc.Ua.IServiceResponse, " :
                        "global::Opc.Ua.IServiceRequest, ");

            Parameter[] fields = GetFields(dataType);

            context.Template.AddReplacement(
                Tokens.NodeClass,
                dataType.GetNodeClassAsString());
            context.Template.AddReplacement(
                Tokens.Description,
                dataType.Description != null ? dataType.Description.Value : string.Empty);
            context.Template.AddReplacement(
                Tokens.TypeName,
                dataType.SymbolicName.Name);
            context.Template.AddReplacement(
                Tokens.NamespaceUri,
                m_context.ModelDesign.Namespaces.GetConstantSymbolForNamespace(
                    dataType.SymbolicName.Namespace));
            context.Template.AddReplacement(
                Tokens.NamespacePrefix,
                m_context.ModelDesign.Namespaces.GetNamespacePrefix(
                    dataType.SymbolicId.Namespace));
            string? xmlNamespaceUri =
                m_context.ModelDesign.Namespaces.GetConstantForXmlNamespace(
                    dataType.SymbolicId.Namespace);
            context.Template.AddReplacement(
                Tokens.XmlNamespaceUri,
                xmlNamespaceUri);

            context.Template.AddBrowseNameReplacement(
                Tokens.BrowseName,
                Tokens.BrowseNameLiteral,
                dataType.SymbolicName.Name,
                m_logger);
            context.Template.AddReplacement(
                Tokens.ClassName,
                dataType.SymbolicName.Name);
            context.Template.AddReplacement(
                Tokens.BrowseNameNamespacePrefix,
                m_context.ModelDesign.Namespaces.GetNamespacePrefix(
                    dataType.SymbolicName.Namespace));
            context.Template.AddReplacement(
                Tokens.BrowseNameNamespaceUri,
                m_context.ModelDesign.Namespaces.GetConstantSymbolForNamespace(
                    dataType.SymbolicName.Namespace));

            context.Template.AddReplacement(
                Tokens.BaseType,
                dataType.GetBaseClassName(m_context.ModelDesign.Namespaces));
            context.Template.AddReplacement(
                Tokens.BaseTypeNamespacePrefix,
                m_context.ModelDesign.Namespaces.GetNamespacePrefix(
                    dataType.BaseTypeNode!.SymbolicId.Namespace));
            context.Template.AddReplacement(
                Tokens.BaseTypeNamespaceUri,
                m_context.ModelDesign.Namespaces.GetConstantSymbolForNamespace(
                    dataType.BaseTypeNode.SymbolicId.Namespace));

            List<Parameter>? completeListOfFields = null;
            bool hasAncestorWithOptionalFields = false;

            if (dataType.IsStructure)
            {
                List<DataTypeDesign> inheritanceTree = [dataType];
                var parentDataType = dataType.BaseTypeNode as DataTypeDesign;

                while (parentDataType != null &&
                    parentDataType.SymbolicId != new XmlQualifiedName("Structure", Namespaces.OpcUa) &&
                    parentDataType.SymbolicId != new XmlQualifiedName("Union", Namespaces.OpcUa))
                {
                    inheritanceTree.Add(parentDataType);
                    if (parentDataType.HasFields &&
                        parentDataType.Fields != null &&
                        parentDataType.Fields.Any(f => f.IsOptional))
                    {
                        hasAncestorWithOptionalFields = true;
                    }
                    parentDataType = parentDataType.BaseTypeNode as DataTypeDesign;
                }

                completeListOfFields = [];

                for (int ii = inheritanceTree.Count - 1; ii >= 0; ii--)
                {
                    foreach (object field in GetFields(inheritanceTree[ii]))
                    {
                        var parameter = (Parameter)field;

                        if (parameter.IsOptional)

                        {
                            completeListOfFields.Add(parameter);
                        }
                    }
                }
            }

            context.Template.AddReplacement(
                Tokens.EncodingMaskModifier,
                hasAncestorWithOptionalFields ? "override " : "virtual ");
            context.Template.AddReplacement(
                Tokens.EncodingMaskFieldNamesModifier,
                hasAncestorWithOptionalFields ? "override " : "virtual ");
            context.Template.AddReplacement(
                Tokens.EncodingMaskEncode,
                hasAncestorWithOptionalFields
                    ? string.Empty
                    : $$"""
                    encoder.PushNamespace({{xmlNamespaceUri}});
                    encoder.WriteEncodingMask((uint)EncodingMask);
                    encoder.PopNamespace();
                    """);
            context.Template.AddReplacement(
                Tokens.EncodingMaskDecode,
                hasAncestorWithOptionalFields
                    ? string.Empty
                    : $$"""
                    decoder.PushNamespace({{xmlNamespaceUri}});
                    EncodingMask = decoder.ReadEncodingMask(EncodingMaskFieldNames);
                    decoder.PopNamespace();
                    """);

            // TODO: context.Template.AddReplacement(
            // TODO:     Tokens.IsAbstract,
            // TODO:     dataType.IsAbstract ? "abstract " : string.Empty);

            if (!dataType.IsOptionSet)
            {
                context.Template.AddReplacement(Tokens.Flags, string.Empty);
                context.Template.AddReplacement(Tokens.BasicType, string.Empty);
            }
            else
            {
                context.Template.AddReplacement(Tokens.Flags, "[global::System.FlagsAttribute]");
                context.Template.AddReplacement(
                    Tokens.BasicType,
                    CoreUtils.Format(" : global::System.{0}", dataType.BaseType.Name));

                var baseType = dataType.BaseTypeNode as DataTypeDesign;

                List<Parameter> clone = [];

                if (baseType?.SymbolicId != new XmlQualifiedName("OptionSet", Namespaces.OpcUa))
                {
                    var first = (Parameter?)fields.GetValue(0);

                    clone.Add(new Parameter
                    {
                        Name = "None",
                        Identifier = 0,
                        IdentifierSpecified = true,
                        DataTypeNode = first!.DataTypeNode,
                        DataType = first.DataType,
                        Parent = first.Parent,
                        Description = new Schema.Model.LocalizedText
                        {
                            Value = "No value specified."
                        }
                    });

                    clone.AddRange(fields.Cast<Parameter>());
                }

                fields = [.. clone];
            }

            AddEncodingIdReplacements(context, dataType);

            context.Template.AddReplacement(
                Tokens.ListOfSwitchFields,
                fields,
                LoadTemplate_ListOfSwitchFields);

            context.Template.AddReplacement(
                Tokens.ListOfEncodingMaskFields,
                completeListOfFields?.ToArray() ?? fields,
                LoadTemplate_ListOfEncodingMaskFields);

            context.Template.AddReplacement(
                Tokens.ListOfEncodedFields,
                fields,
                LoadTemplate_ListOfEncodedFields);

            context.Template.AddReplacement(
                Tokens.ListOfDecodedFields,
                fields,
                LoadTemplate_ListOfDecodedFields);

            context.Template.AddReplacement(
                Tokens.ListOfComparedFields,
                fields,
                LoadTemplate_ListOfComparedFields);

            context.Template.AddReplacement(
                Tokens.ListOfClonedFields,
                fields,
                LoadTemplate_ListOfClonedFields);

            context.Template.AddReplacement(
                Tokens.ListOfChildHashes,
                DataTypeTemplates.HashProperty,
                fields,
                WriteTemplate_ListOfChildHashes);

            context.Template.AddReplacement(
                Tokens.ListOfAppendStringFields,
                DataTypeTemplates.AddPropertyToStringBuilder,
                fields,
                WriteTemplate_ListOfProperties);

            context.Template.AddReplacement(
                Tokens.ListOfSwitchFieldNames,
                fields,
                LoadTemplate_ListOfSwitchFields);

            context.Template.AddReplacement(
                Tokens.ListOfEncodingMaskFieldNames,
                completeListOfFields?.ToArray() ?? fields,
                LoadTemplate_ListOfEncodingMaskFields);

            context.Template.AddReplacement(
                Tokens.ListOfFieldInitializers,
                fields,
                LoadTemplate_ListOfFieldInitializers);

            context.Template.AddReplacement(
                Tokens.ListOfFieldResets,
                GetInheritedFieldResets(dataType),
                LoadTemplate_ListOfFieldResets);

            context.Template.AddReplacement(
                Tokens.ListOfFields,
                fields,
                LoadTemplate_ListOfFields);

            context.Template.AddReplacement(
                Tokens.ListOfProperties,
                fields,
                LoadTemplate_ListOfProperties,
                WriteTemplate_ListOfProperties);

            return context.Template.Render();
        }

        private TemplateString? LoadTemplate_ListOfFields(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            context.Out.WriteLine(
                "private {0} {1};",
                field.DataTypeNode!.GetDotNetTypeName(
                    field.ValueRank,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    nullable: NullableAnnotation.NullableExceptDataTypes,
                    useMatrixTypeInsteadOfVariant: field.DataTypeNode!.SupportsMatrixOf()),
                field.GetChildFieldName());

            return null;
        }

        private TemplateString? LoadTemplate_ListOfSwitchFields(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            var dataType = (DataTypeDesign)field.Parent;

            int index = context.Index + 1;
            bool isLast = index == dataType.Fields.Length;

            if (context.Token == Tokens.ListOfSwitchFieldNames)
            {
                // The wire name, escaped into a C# literal. The decoded value is
                // unchanged; a name containing a quote or a backslash would
                // otherwise not compile.
                context.Out.Write(field.Name.AsStringLiteral());
            }
            else
            {
                context.Out.Write(field.GetFieldsEnumMemberName());
                context.Out.Write(" = ");
                context.Out.Write(index.ToString(CultureInfo.InvariantCulture));
            }
            if (!isLast)
            {
                context.Out.Write(",");
            }
            context.Out.WriteLine();
            return null;
        }

        private TemplateString? LoadTemplate_ListOfEncodingMaskFields(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            int index = context.Index;
            if (field.IsOptional)
            {
                if (context.Token == Tokens.ListOfEncodingMaskFieldNames)
                {
                    // The wire name, escaped into a C# literal.
                    context.Out.Write(field.Name.AsStringLiteral());
                }
                else
                {
                    // The binary encoding mask is 32 bits wide (OPC 10000-6
                    // 5.2.7), so the 33rd optional field has no bit to occupy.
                    // "1 << 32" wraps back to 1 in C#, which would silently give
                    // it the first field's bit: fail the generation instead.
                    if (index >= kEncodingMaskBits)
                    {
                        throw new InvalidOperationException(CoreUtils.Format(
                            "Data type '{0}' declares more than {1} optional " +
                            "fields. The binary encoding mask cannot address " +
                            "field '{2}'.",
                            (field.Parent as DataTypeDesign)?.SymbolicName?.Name,
                            kEncodingMaskBits,
                            field.Name));
                    }
                    context.Out.Write(field.GetFieldsEnumMemberName());
                    context.Out.Write(" = 0x{0:X}", 1u << index);
                }
                context.Out.WriteLine(",");
            }
            return null;
        }

        private TemplateString? LoadTemplate_ListOfEncodedFields(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            var dataType = (DataTypeDesign)field.Parent;
            bool isUnion = dataType.IsUnion;

            if (isUnion)
            {
                context.Out.WriteLine(
                    $"case {dataType.SymbolicName.Name}Fields.{field.GetFieldsEnumMemberName()}:");
                context.Out.WriteLine("{");
            }

            if (field.IsOptional)
            {
                context.Out.WriteLine(
                    $"if ((EncodingMask & (uint){dataType.SymbolicName.Name}Fields." +
                    $"{field.GetFieldsEnumMemberName()}) != 0) ");
            }

            string functionName = field.DataTypeNode!.BasicDataType.ToString();
            // Escaped, not interpolated raw: the wire name is authored data and
            // a quote or backslash in it would break the emitted literal.
            string wireName = field.Name.AsStringLiteral();
            string fieldName = isUnion ? $"fieldName ?? {wireName}" : wireName;
            string valueName = field.GetPropertyName();

            if (field.ValueRank == ValueRank.OneOrMoreDimensions &&
                field.DataTypeNode.SupportsMatrixOf())
            {
                EmitMatrixWriteCall(context, field, fieldName, valueName);
                if (isUnion)
                {
                    context.Out.WriteLine("break;");
                    context.Out.WriteLine("}");
                }
                return null;
            }

            switch (field.DataTypeNode.BasicDataType)
            {
                case BasicDataType.Number:
                case BasicDataType.Integer:
                case BasicDataType.UInteger:
                case BasicDataType.BaseDataType:
                    functionName = "Variant";
                    break;
                case BasicDataType.Structure:
                    functionName = "ExtensionObject";
                    break;
                case BasicDataType.Enumeration:
                    if (field.DataType == new XmlQualifiedName("Enumeration", Namespaces.OpcUa))
                    {
                        functionName = "Int32";
                        break;
                    }

                    if (field.DataTypeNode.IsOptionSet)
                    {
                        if (field.DataTypeNode.BaseTypeNode!.SymbolicId ==
                            new XmlQualifiedName("OptionSet", Namespaces.OpcUa))
                        {
                            functionName = "Encodeable";
                            break;
                        }

                        var baseTypeNode = (DataTypeDesign)field.DataTypeNode.BaseTypeNode;
                        functionName = baseTypeNode.BasicDataType.ToString();
                        break;
                    }

                    functionName = "Enumerated";

                    if (field.ValueRank == ValueRank.Array)
                    {
                        context.Out.WriteLine(
                            "encoder.WriteEnumeratedArray({0}, {1});",
                            fieldName,
                            valueName);
                        if (isUnion)
                        {
                            context.Out.WriteLine("break;");
                            context.Out.WriteLine("}");
                        }

                        return null;
                    }

                    break;
                case BasicDataType.UserDefined:
                    if (!field.AllowSubTypes)
                    {
                        // Write as encodeable as we do not allow sub type values
                        functionName = "Encodeable";
                        if (field.ValueRank == ValueRank.Array)
                        {
                            context.Out.WriteLine(
                                "encoder.WriteEncodeableArray({0}, {1});",
                                fieldName,
                                valueName);
                            if (isUnion)
                            {
                                context.Out.WriteLine("break;");
                                context.Out.WriteLine("}");
                            }
                            return null;
                        }
                        break;
                    }

                    // Write as array

                    if (field.ValueRank == ValueRank.Array)
                    {
                        context.Out.WriteLine(
                            "encoder.WriteEncodeableArrayAsExtensionObjects({0}, {1});",
                            fieldName,
                            valueName);
                        if (isUnion)
                        {
                            context.Out.WriteLine("break;");
                            context.Out.WriteLine("}");
                        }

                        return null;
                    }

                    // Write as scalar

                    if (field.ValueRank == ValueRank.Scalar)
                    {
                        context.Out.WriteLine(
                            "encoder.WriteEncodeableAsExtensionObject({0}, {1});",
                            fieldName,
                            valueName);

                        if (isUnion)
                        {
                            context.Out.WriteLine("break;");
                            context.Out.WriteLine("}");
                        }

                        return null;
                    }

                    // Matrix is intercepted at the top of the method when
                    // SupportsMatrixOf is true. Everything else (e.g. exotic
                    // ValueRank values that are neither Scalar nor Array) falls
                    // through to the Variant fallback below.

                    break;
            }

            if (field.ValueRank == ValueRank.Array)

            {
                functionName += "Array";
            }
            else if (field.ValueRank != ValueRank.Scalar)
            {
                functionName = "Variant";
            }

            context.Out.Write($"encoder.Write{functionName}({fieldName}, {valueName}");

            context.Out.WriteLine(");");

            if (isUnion)
            {
                context.Out.WriteLine("break;");
                context.Out.WriteLine("}");
            }
            return null;
        }

        private TemplateString? LoadTemplate_ListOfDecodedFields(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            var dataType = (DataTypeDesign)field.Parent;
            bool isUnion = dataType.IsUnion;
            if (isUnion)
            {
                context.Out.WriteLine(
                    $"case {dataType.SymbolicName.Name}Fields.{field.GetFieldsEnumMemberName()}:");
                context.Out.WriteLine("{");
            }

            if (field.IsOptional)
            {
                context.Out.WriteLine(
                    $"if ((EncodingMask & (uint){dataType.SymbolicName.Name}Fields." +
                    $"{field.GetFieldsEnumMemberName()}) != 0) ");
            }

            string valueName = field.GetPropertyName();
            // Escaped, not interpolated raw - see the encoder sibling.
            string wireName = field.Name.AsStringLiteral();
            string fieldName = isUnion ? $"fieldName ?? {wireName}" : wireName;

            if (field.ValueRank == ValueRank.OneOrMoreDimensions &&
                field.DataTypeNode!.SupportsMatrixOf())
            {
                EmitMatrixReadCall(context, field, valueName, fieldName);
                if (isUnion)
                {
                    context.Out.WriteLine("break;");
                    context.Out.WriteLine("}");
                }
                return null;
            }

            string typeName = field.ValueRank == ValueRank.Array ? "Array" : string.Empty;
            string functionName;
            switch (field.DataTypeNode!.BasicDataType)
            {
                case BasicDataType.Number:
                case BasicDataType.Integer:
                case BasicDataType.UInteger:
                case BasicDataType.BaseDataType:
                    functionName = "Variant" + typeName;
                    break;
                case BasicDataType.Structure:
                    functionName = "ExtensionObject" + typeName;
                    break;
                case BasicDataType.Enumeration:
                    if (field.DataType ==
                        new XmlQualifiedName("Enumeration", Namespaces.OpcUa))
                    {
                        functionName = "Int32" + typeName;
                        break;
                    }

                    if (field.DataTypeNode.IsOptionSet)
                    {
                        if (field.DataTypeNode.BaseTypeNode!.SymbolicId ==
                            new XmlQualifiedName("OptionSet", Namespaces.OpcUa))
                        {
                            functionName = CoreUtils.Format(
                                "Encodeable{0}<{1}>",
                                typeName,
                                field.DataTypeNode.GetDotNetTypeName(
                                    ValueRank.Scalar,
                                    m_context.ModelDesign.TargetNamespace.Value,
                                    m_context.ModelDesign.Namespaces,
                                    nullable: NullableAnnotation.NonNullable));
                            break;
                        }

                        var fdt = (DataTypeDesign)field.DataTypeNode.BaseTypeNode;
                        functionName = fdt.BasicDataType.ToString() + typeName;
                        break;
                    }

                    functionName = CoreUtils.Format(
                        "Enumerated{0}<{1}>",
                        typeName,
                        field.DataTypeNode.GetDotNetTypeName(
                            ValueRank.Scalar,
                            m_context.ModelDesign.TargetNamespace.Value,
                            m_context.ModelDesign.Namespaces,
                            nullable: NullableAnnotation.NonNullable));
                    break;
                case BasicDataType.UserDefined:
                    if (IsReusableStructureField(field))
                    {
                        // Decoded into the instance Initialize() rented for the
                        // field, which nothing else references, instead of a new
                        // one that replaces it.
                        context.Out.WriteLine(
                            "{0} = global::Opc.Ua.DecoderExtensions.ReadEncodeableInto<{1}>(decoder, {2}, {3});",
                            valueName,
                            field.DataTypeNode.GetDotNetTypeName(
                                ValueRank.Scalar,
                                m_context.ModelDesign.TargetNamespace.Value,
                                m_context.ModelDesign.Namespaces,
                                nullable: NullableAnnotation.NonNullable),
                            fieldName,
                            field.GetChildFieldName());
                        return null;
                    }
                    if (!field.AllowSubTypes)
                    {
                        // Read as encodeable as we do not allow subtype values
                        functionName = CoreUtils.Format(
                            "Encodeable{0}<{1}>",
                            typeName,
                            field.DataTypeNode.GetDotNetTypeName(
                            ValueRank.Scalar,
                            m_context.ModelDesign.TargetNamespace.Value,
                            m_context.ModelDesign.Namespaces,
                            nullable: NullableAnnotation.NonNullable));
                        break;
                    }

                    context.Out.Write($"{valueName} = ");
                    string elementName = field.DataTypeNode.GetDotNetTypeName(
                        ValueRank.Scalar,
                        m_context.ModelDesign.TargetNamespace.Value,
                        m_context.ModelDesign.Namespaces,
                        nullable: NullableAnnotation.NonNullable);

                    // Read array

                    if (field.ValueRank == ValueRank.Array)
                    {
                        context.Out.WriteLine(
                            $"decoder.ReadEncodeableArrayAsExtensionObjects<{elementName}>({fieldName});");
                        if (isUnion)
                        {
                            context.Out.WriteLine("break;");
                            context.Out.WriteLine("}");
                        }

                        return null;
                    }

                    // Read scalar

                    if (field.ValueRank == ValueRank.Scalar)
                    {
                        context.Out.WriteLine(
                            $"decoder.ReadEncodeableAsExtensionObject<{elementName}>({fieldName});");
                        if (isUnion)
                        {
                            context.Out.WriteLine("break;");
                            context.Out.WriteLine("}");
                        }

                        return null;
                    }

                    // Matrix or other non-scalar, non-array
                    functionName = "Variant";
                    break;
                default:
                    functionName = field.DataTypeNode.BasicDataType.ToString() + typeName;
                    break;
            }
            if (field.ValueRank is not ValueRank.Scalar and not ValueRank.Array)
            {
                functionName = "Variant";
            }
            context.Out.WriteLine("{0} = decoder.Read{1}({2});", valueName, functionName, fieldName);
            if (isUnion)
            {
                context.Out.WriteLine("break;");
                context.Out.WriteLine("}");
            }

            return null;
        }

        /// <summary>
        /// Emit the encoder call for a structure field whose ValueRank is
        /// <see cref="ValueRank.OneOrMoreDimensions"/>. The field is
        /// generated as a typed <c>MatrixOf&lt;T&gt;</c> and encoded as the
        /// inline matrix OPC 10000-6 5.2.5 prescribes for a structure field -
        /// the dimensions followed by the flattened values, without any
        /// Variant framing - exactly as the DataTypeDefinition driven codec
        /// (<c>Structure.EncodeProperty</c>) writes the same field: through
        /// <c>WriteEncodeableMatrix</c> for concrete <see cref="IEncodeable"/>
        /// matrices and through <c>EncoderExtensions.WriteInlineMatrixValue</c>
        /// (which keeps an empty matrix at two dimensions) for everything else.
        /// </summary>
        private static void EmitMatrixWriteCall(
            ILoadContext context,
            Parameter field,
            string fieldName,
            string valueName)
        {
            if (IsConcreteEncodeableMatrix(field))
            {
                context.Out.WriteLine(
                    "encoder.WriteEncodeableMatrix({0}, {1});",
                    fieldName,
                    valueName);
                return;
            }

            if (field.DataTypeNode!.BasicDataType == BasicDataType.UserDefined &&
                !field.DataTypeNode.IsEnumeration)
            {
                // UserDefined structure with AllowSubTypes - a matrix of
                // extension objects. FromStructure turns a null matrix into a
                // null Variant, which carries no shape; keep a null matrix.
                context.Out.WriteLine(
                    "global::Opc.Ua.EncoderExtensions.WriteInlineMatrixValue(encoder, {0}, {1}.IsNull ? " +
                    "global::Opc.Ua.Variant.From(default(global::Opc.Ua.MatrixOf<global::Opc.Ua.ExtensionObject>)) : " +
                    "global::Opc.Ua.Variant.FromStructure({1}));",
                    fieldName,
                    valueName);
                return;
            }

            // Primitives, enumerations, Structure (ExtensionObject),
            // Number/Integer/UInteger/BaseDataType (Variant) all flow
            // through the typed Variant.From overloads.
            context.Out.WriteLine(
                "global::Opc.Ua.EncoderExtensions.WriteInlineMatrixValue(encoder, {0}, global::Opc.Ua.Variant.From({1}));",
                fieldName,
                valueName);
        }

        /// <summary>
        /// Emit the decoder call for a structure field whose ValueRank is
        /// <see cref="ValueRank.OneOrMoreDimensions"/>. Mirrors
        /// <see cref="EmitMatrixWriteCall"/> and <c>Structure.DecodeProperty</c>,
        /// which reads the inline matrix with the field's type info.
        /// </summary>
        private void EmitMatrixReadCall(
            ILoadContext context,
            Parameter field,
            string valueName,
            string fieldName)
        {
            if (IsConcreteEncodeableMatrix(field))
            {
                string elementName = field.DataTypeNode!.GetDotNetTypeName(
                    ValueRank.Scalar,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    nullable: NullableAnnotation.NonNullable);
                context.Out.WriteLine(
                    "{0} = decoder.ReadEncodeableMatrix<{1}>({2});",
                    valueName,
                    elementName,
                    fieldName);
                return;
            }

            string getter = GetMatrixVariantGetter(field);
            context.Out.WriteLine(
                "{0} = decoder.ReadVariantValue({1}, global::Opc.Ua.TypeInfo.Create(" +
                "global::Opc.Ua.BuiltInType.{2}, {3})).{4};",
                valueName,
                fieldName,
                GetMatrixBuiltInType(field),
                GetMatrixValueRankAsCode(field),
                getter);
        }

        /// <summary>
        /// The built-in type the elements of a matrix field are encoded with.
        /// Matches the type a DataTypeDefinition driven decoder resolves for
        /// the field (enumerations, subtyped structures as extension objects,
        /// abstract numbers as Variants).
        /// </summary>
        private static string GetMatrixBuiltInType(Parameter field)
        {
            DataTypeDesign? type = field.DataTypeNode;
            switch (type!.BasicDataType)
            {
                case BasicDataType.UserDefined:
                    return type.IsEnumeration ? "Enumeration" : "ExtensionObject";
                case BasicDataType.Enumeration:
                    if (type.SymbolicId ==
                        new XmlQualifiedName("Enumeration", Namespaces.OpcUa))
                    {
                        return "Int32";
                    }
                    if (type.IsOptionSet &&
                        type.BaseTypeNode is DataTypeDesign optionSetBase)
                    {
                        return optionSetBase.BasicDataType.ToString();
                    }
                    return "Enumeration";
                case BasicDataType.Structure:
                    return "ExtensionObject";
                case BasicDataType.BaseDataType:
                case BasicDataType.Number:
                case BasicDataType.Integer:
                case BasicDataType.UInteger:
                    return "Variant";
                default:
                    return type.BasicDataType.ToString();
            }
        }

        /// <summary>
        /// The value rank of a matrix field: the number of ArrayDimensions
        /// entries. Without them the rank is unknown and the field is read as
        /// a two dimensional matrix; the decoders take the actual rank from
        /// the encoded dimensions.
        /// </summary>
        private static string GetMatrixValueRankAsCode(Parameter field)
        {
            int rank = string.IsNullOrWhiteSpace(field.ArrayDimensions)
                ? 0
                : field.ArrayDimensions.Split([','], StringSplitOptions.RemoveEmptyEntries).Length;
            return rank > 2
                ? rank.ToString(CultureInfo.InvariantCulture)
                : "global::Opc.Ua.ValueRanks.TwoDimensions";
        }

        /// <summary>
        /// Returns true if the field should be encoded as a concrete
        /// <c>WriteEncodeableMatrix</c> / <c>ReadEncodeableMatrix</c> call
        /// (i.e. user-defined structure without <c>AllowSubTypes</c>, or an
        /// <c>OptionSet</c> whose base type is the abstract
        /// <c>OptionSet</c> structure).
        /// </summary>
        internal static bool IsConcreteEncodeableMatrix(Parameter field)
        {
            DataTypeDesign? type = field.DataTypeNode;
            if (field.AllowSubTypes)
            {
                return false;
            }
            if (type!.BasicDataType == BasicDataType.UserDefined &&
                !type.IsEnumeration)
            {
                return true;
            }
            if (type.BasicDataType == BasicDataType.Enumeration &&
                type.IsOptionSet &&
                type.BaseTypeNode?.SymbolicId ==
                    new XmlQualifiedName("OptionSet", Namespaces.OpcUa))
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// Returns the <see cref="Variant"/> matrix getter expression for the
        /// given matrix-typed field. Caller composes this with
        /// <c>decoder.ReadVariant(...)</c>.
        /// </summary>
        private string GetMatrixVariantGetter(Parameter field)
        {
            DataTypeDesign? type = field.DataTypeNode;
            BasicDataType basic = type!.BasicDataType;

            // UserDefined structure with AllowSubTypes - decode through
            // GetStructureMatrix<T> which unwraps extension objects.
            if (basic == BasicDataType.UserDefined && !type.IsEnumeration)
            {
                string elementName = type.GetDotNetTypeName(
                    ValueRank.Scalar,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    nullable: NullableAnnotation.NonNullable);
                return CoreUtils.Format(
                    "GetStructureMatrix<{0}>(context: decoder.Context)", elementName);
            }

            // User-defined typed enum.
            if (basic == BasicDataType.UserDefined && type.IsEnumeration)
            {
                string elementName = type.GetDotNetTypeName(
                    ValueRank.Scalar,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    nullable: NullableAnnotation.NonNullable);
                return CoreUtils.Format(
                    "GetEnumerationMatrix<{0}>()", elementName);
            }

            if (basic == BasicDataType.Enumeration)
            {
                // The well-known abstract "Enumeration" data type maps to
                // MatrixOf<int> in the generated code.
                if (type.SymbolicId ==
                    new XmlQualifiedName("Enumeration", Namespaces.OpcUa))
                {
                    return "GetInt32Matrix()";
                }
                // OptionSet whose base is a primitive integer (UInt32 etc.)
                // is represented as a matrix of that primitive type.
                if (type.IsOptionSet &&
                    type.BaseTypeNode is DataTypeDesign optionSetBase)
                {
                    return CoreUtils.Format(
                        "Get{0}Matrix()", optionSetBase.BasicDataType);
                }
                // Typed enumeration.
                string elementName = type.GetDotNetTypeName(
                    ValueRank.Scalar,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    nullable: NullableAnnotation.NonNullable);
                return CoreUtils.Format(
                    "GetEnumerationMatrix<{0}>()", elementName);
            }

            if (basic == BasicDataType.Structure)
            {
                return "GetExtensionObjectMatrix()";
            }

            if (basic is BasicDataType.BaseDataType
                or BasicDataType.Number
                or BasicDataType.Integer
                or BasicDataType.UInteger)
            {
                return "GetVariantMatrix()";
            }

            // Primitive built-in types: Boolean, SByte, Byte, Int16, UInt16,
            // Int32, UInt32, Int64, UInt64, Float, Double, String, DateTime,
            // Guid, ByteString, XmlElement, NodeId, ExpandedNodeId,
            // StatusCode, QualifiedName, LocalizedText, DataValue.
            return CoreUtils.Format("Get{0}Matrix()", basic);
        }

        private TemplateString? LoadTemplate_ListOfComparedFields(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            var dataType = (DataTypeDesign)field.Parent;
            if (dataType.IsUnion)
            {
                context.Out.WriteLine(
                    $"case {dataType.SymbolicName.Name}Fields.{field.GetFieldsEnumMemberName()}:");
                context.Out.WriteLine("{");
            }

            if (field.IsOptional)
            {
                context.Out.WriteLine(
                    $"if ((EncodingMask & (uint){dataType.SymbolicName.Name}Fields." +
                    $"{field.GetFieldsEnumMemberName()}) != 0) ");
            }

            if (IsFloatingPointScalar(field) ||
                !field.DataTypeNode!.IsDotNetEqualityComparable(field.ValueRank))
            {
                context.Out.WriteLine(
                    "if (!global::Opc.Ua.CoreUtils.IsEqual({0}, value.{0}))",
                    field.GetChildFieldName());
            }
            else
            {
                context.Out.WriteLine(
                    "if ({0} != value.{0})",
                    field.GetChildFieldName());
            }
            context.Out.WriteLine("{");
            context.Out.WriteLine("    return false;");
            context.Out.WriteLine("}");

            if (dataType.IsUnion)
            {
                context.Out.WriteLine("break;");
                context.Out.WriteLine("}");
            }

            return null;

            // The != operator is not reflexive for scalar floating point values:
            // NaN != NaN is true, which would make a decoded value compare unequal
            // to itself. Route those through CoreUtils.IsEqual (which uses the
            // NaN-aware IEquatable comparer). Array / matrix / Variant forms already
            // compare NaN-safely via ArrayOf/MatrixOf/Variant.
            static bool IsFloatingPointScalar(Parameter field) =>
                field.ValueRank == ValueRank.Scalar &&
                field.DataTypeNode != null &&
                (field.DataTypeNode.BasicDataType == BasicDataType.Float ||
                    field.DataTypeNode.BasicDataType == BasicDataType.Double);
        }

        private TemplateString? LoadTemplate_ListOfClonedFields(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            var dataType = (DataTypeDesign)field.Parent;
            if (dataType.IsUnion)
            {
                context.Out.WriteLine(
                    $"case {dataType.SymbolicName.Name}Fields.{field.GetFieldsEnumMemberName()}:");
                context.Out.WriteLine("{");
            }

            if (field.IsOptional)
            {
                context.Out.WriteLine(
                    $"if ((EncodingMask & (uint){dataType.SymbolicName.Name}Fields." +
                    $"{field.GetFieldsEnumMemberName()}) != 0) ");
            }

            if (field.DataTypeNode!.NeedsCloning())
            {
                context.Out.WriteLine("clone.{0} = ({1})global::Opc.Ua.CoreUtils.Clone(this.{0});",
                    field.GetChildFieldName(),
                    field.DataTypeNode!.GetDotNetTypeName(
                        field.ValueRank,
                        m_context.ModelDesign.TargetNamespace.Value,
                        m_context.ModelDesign.Namespaces,
                        nullable: NullableAnnotation.NullableExceptDataTypes,
                        useMatrixTypeInsteadOfVariant: field.DataTypeNode!.SupportsMatrixOf()));
            }
            else
            {
                context.Out.WriteLine("clone.{0} = this.{0};",
                    field.GetChildFieldName());
            }

            if (dataType.IsUnion)
            {
                context.Out.WriteLine("break;");
                context.Out.WriteLine("}");
            }

            return null;
        }

        private TemplateString? LoadTemplate_ListOfFieldInitializers(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }

            context.Out.WriteLine(
                "{0} = {1};",
                field.GetChildFieldName(),
                GetFieldInitializerAsCode(field));
            return null;
        }

        /// <summary>
        /// True for a mandatory scalar field of a pooled structure class that
        /// this model generates, such as the ResponseHeader of a response or
        /// the NotificationMessage of a PublishResponse. Initialize() rents its
        /// value from the pool of the field's type and the binary decoder
        /// decodes into that value, so neither constructing nor decoding nor
        /// recycling the structure allocates the field.
        /// </summary>
        private bool IsReusableStructureField(Parameter field)
        {
            if (field.ValueRank != ValueRank.Scalar ||
                field.IsOptional ||
                field.AllowSubTypes ||
                field.DefaultValue != null ||
                field.Parent is not DataTypeDesign { IsUnion: false } ||
                field.DataTypeNode is not DataTypeDesign type)
            {
                return false;
            }
            return type.BasicDataType == BasicDataType.UserDefined &&
                type.IsStructure &&
                !type.IsAbstract &&
                !type.IsValueType &&
                !type.IsPartOfOpcUaTypesLibrary() &&
                IsGeneratedInThisModel(type) &&
                !DecodesOnlyPartOfItsFields(type) &&
                !IsRecursiveStructureField(field);
        }

        /// <summary>
        /// True when decoding into an existing instance of the type can leave
        /// a field of the previous message in place: a union decodes only its
        /// active member, and a structure with optional fields (its own or
        /// inherited) only the fields its encoding mask sets. Such a value is
        /// decoded into a new instance instead.
        /// </summary>
        private static bool DecodesOnlyPartOfItsFields(DataTypeDesign type)
        {
            for (DataTypeDesign? current = type;
                current != null && current.IsStructure;
                current = current.BaseTypeNode as DataTypeDesign)
            {
                if (current.IsUnion ||
                    (current.Fields != null && current.Fields.Any(f => f.IsOptional)))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Returns the code of the value a newly constructed instance
        /// assigns to the field.
        /// </summary>
        private string GetFieldInitializerAsCode(Parameter field)
        {
            if (IsRecursiveStructureField(field))
            {
                // A structure field with no declared default value is normally
                // initialized eagerly with new T(). When T can reach itself
                // through such fields the constructor would recurse until the
                // stack overflows, so the field is left null and the caller
                // assigns it on demand. Optional fields are absent by default
                // anyway, and a mandatory recursive field has no finite
                // default value.
                return "default";
            }

            if (IsReusableStructureField(field))
            {
                // Rented from the pool of the field's type, where a consumer that
                // is done with a decoded structure returns it.
                string typeName = field.DataTypeNode!.GetDotNetTypeName(
                    ValueRank.Scalar,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    nullable: NullableAnnotation.NonNullable);
                return $"({typeName}){typeName}Activator.Instance.CreateInstance()";
            }

            return field.DataTypeNode!.GetValueAsCode(
                field.ValueRank,
                field.DefaultValue,
                null,
                false,
                m_context.ModelDesign.TargetNamespace.Value,
                m_context.ModelDesign.Namespaces,
                m_messageContext,
                () => AddXmlInitializerForComplexValue(
                    field,
                    field.ValueRank,
                    field.DataTypeNode!,
                    field.DefaultValue)!);
        }

        /// <summary>
        /// Returns the fields a pooled instance must reset in addition to
        /// what its own <c>Initialize()</c> and the base type's
        /// <c>ResetForReuse()</c> restore: the fields of the ancestors that
        /// do not have a pooled extension of their own (abstract structures
        /// and structures of the Opc.Ua.Types library). They are reset
        /// through their public properties. A string entry is emitted as is.
        /// When the nearest pooled ancestor is generated by another model
        /// its <c>ResetForReuse()</c> is not relied upon (see
        /// <see cref="DataTypeTemplates.ForeignDerivedPooledExtensionClass"/>),
        /// so the fields of the whole chain are reset.
        /// </summary>
        private List<object> GetInheritedFieldResets(DataTypeDesign dataType)
        {
            DataTypeDesign? poolableBase = GetPoolableBase(dataType);
            bool resetWholeChain = poolableBase != null && !IsGeneratedInThisModel(poolableBase);
            var ancestors = new List<DataTypeDesign>();
            for (var current = dataType.BaseTypeNode as DataTypeDesign;
                current != null &&
                current.IsStructure &&
                current.BasicDataType == BasicDataType.UserDefined;
                current = current.BaseTypeNode as DataTypeDesign)
            {
                if (!resetWholeChain &&
                    !current.IsAbstract &&
                    !current.IsPartOfOpcUaTypesLibrary())
                {
                    // Has a pooled extension that resets its own chain.
                    break;
                }
                ancestors.Insert(0, current);
            }

            var resets = new List<object>();
            foreach (DataTypeDesign ancestor in ancestors)
            {
                foreach (Parameter field in GetFields(ancestor))
                {
                    resets.Add(field);
                }
            }
            if (!dataType.IsUnion &&
                ancestors.Any(a => a.Fields != null && a.Fields.Any(f => f.IsOptional)))
            {
                resets.Add("EncodingMask = 0;");
            }
            return resets;
        }

        /// <summary>
        /// Emits one property assignment per inherited field that
        /// <see cref="GetInheritedFieldResets"/> selected, restoring the
        /// value a newly constructed instance has.
        /// </summary>
        private TemplateString? LoadTemplate_ListOfFieldResets(ILoadContext context)
        {
            if (context.Target is string line)
            {
                context.Out.WriteLine(line);
                return null;
            }
            if (context.Target is not Parameter field)
            {
                return null;
            }
            context.Out.WriteLine(
                "{0} = {1};",
                field.GetPropertyName(),
                GetFieldInitializerAsCode(field));
            return null;
        }

        /// <summary>
        /// Writes the hash code contribution of a field. It is guarded the
        /// same way IsEqual compares the field: an optional field only when
        /// its encoding mask bit is set, a union member only while it is the
        /// active switch field. Otherwise equal instances could hash
        /// differently.
        /// </summary>
        private bool WriteTemplate_ListOfChildHashes(IWriteContext context)
        {
            if (context.Target is not Parameter field)
            {
                return false;
            }
            var dataType = (DataTypeDesign)field.Parent;
            string condition = string.Empty;
            if (dataType.IsUnion)
            {
                condition =
                    $"if (SwitchField == {dataType.SymbolicName.Name}Fields." +
                    $"{field.GetFieldsEnumMemberName()}) ";
            }
            else if (field.IsOptional)
            {
                condition =
                    $"if ((EncodingMask & (uint){dataType.SymbolicName.Name}Fields." +
                    $"{field.GetFieldsEnumMemberName()}) != 0) ";
            }
            context.Template.AddReplacement(Tokens.HashCondition, condition);

            // IsEqual treats all NaNs as equal (CoreUtils.IsEqual), but on
            // .NET Framework double/float.GetHashCode hash the raw bits, so
            // NaNs with different payloads would hash differently. Hash a
            // canonical NaN, as Variant.GetHashCode does.
            string hashValue = field.GetChildFieldName();
            if (field.ValueRank == ValueRank.Scalar &&
                field.DataTypeNode?.BasicDataType is BasicDataType.Float or BasicDataType.Double)
            {
                string type = field.DataTypeNode.BasicDataType == BasicDataType.Float
                    ? "float"
                    : "double";
                hashValue = $"({type}.IsNaN({hashValue}) ? {type}.NaN : {hashValue})";
            }
            context.Template.AddReplacement(Tokens.HashValue, hashValue);
            return WriteTemplate_ListOfProperties(context);
        }

        private TemplateString? LoadTemplate_ListOfProperties(ILoadContext context)
        {
            if (context.Target is not Parameter field)
            {
                return null;
            }
            var dataType = field.Parent as DataTypeDesign;

            if (dataType!.BasicDataType != BasicDataType.Enumeration)
            {
                if (field.DataTypeNode!.BasicDataType == BasicDataType.UserDefined ||
                    field.ValueRank == ValueRank.Array)
                {
                    // a scalar value type is never null, so it has no null fallback.
                    if (field.AllowSubTypes ||
                        (field.ValueRank != ValueRank.Array &&
                            field.ValueRank != ValueRank.Scalar) ||
                        (field.ValueRank == ValueRank.Scalar &&
                            field.DataTypeNode is DataTypeDesign { IsValueType: true }))
                    {
                        return DataTypeTemplates.ScalarProperty;
                    }
                    return DataTypeTemplates.ArrayProperty;
                }
                return DataTypeTemplates.ScalarProperty;
            }
            return DataTypeTemplates.EnumerationValue;
        }

        private bool WriteTemplate_ListOfProperties(IWriteContext context)
        {
            if (context.Target is not Parameter field)
            {
                return false;
            }
            const bool isRequired = false;
            var dataType = (DataTypeDesign)field.Parent;
            bool emitDefaultValue =
                !field.DataTypeNode!.IsDotNetReferenceType(field.ValueRank);

            context.Template.AddReplacement(
                Tokens.Description,
                field.Description != null ? field.Description.Value : string.Empty);
            context.Template.AddBrowseNameReplacement(
                Tokens.BrowseName,
                Tokens.BrowseNameLiteral,
                field.Name,
                m_logger);
            // The wire name is authored data; the property identifier derived from
            // it has to be a legal, non-colliding C# member name.
            context.Template.AddReplacement(
                Tokens.PropertyName,
                field.GetPropertyName());
            context.Template.AddReplacement(
                Tokens.EnumerationName,
                field.EnsureUniqueEnumName());
            context.Template.AddReplacement(
                Tokens.TypeName,
                field.DataTypeNode!.GetDotNetTypeName(
                field.ValueRank,
                m_context.ModelDesign.TargetNamespace.Value,
                m_context.ModelDesign.Namespaces,
                nullable: NullableAnnotation.NullableExceptDataTypes,
                useMatrixTypeInsteadOfVariant: field.DataTypeNode!.SupportsMatrixOf()));
            context.Template.AddReplacement(
                Tokens.FieldName,
                field.GetChildFieldName());
            context.Template.AddReplacement(
                Tokens.IsRequired,
                isRequired ? "true" : "false");
            context.Template.AddReplacement(
                Tokens.EmitDefaultValue,
                emitDefaultValue ? "true" : "false");
            context.Template.AddReplacement(
                Tokens.FieldIndex,
                CoreUtils.Format("{0}", context.Index + 1));
            context.Template.AddReplacement(
                Tokens.DefaultValue,
                field.DataTypeNode!.GetValueAsCode(
                    field.ValueRank,
                    null,
                    null,
                    false,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    m_messageContext,
                    () => AddXmlInitializerForComplexValue(
                        field,
                        field.ValueRank,
                        field.DataTypeNode!,
                        field.DefaultValue)!));
            context.Template.AddReplacement(
                Tokens.Identifier,
                field.Identifier.ToString(CultureInfo.InvariantCulture));

            if (field.IdentifierInName)

            {
                context.Template.AddReplacement(Tokens.XmlIdentifier, field.Name);
            }
            else
            {
                context.Template.AddReplacement(Tokens.XmlIdentifier,
                    CoreUtils.Format("{0}_{1}", field.Name, field.Identifier));
            }

            if (field.Name == "NodeId" &&
                dataType.BaseTypeNode!.SymbolicName.Name == BrowseNames.HistoryUpdateDetails)
            {
                context.Template.AddReplacement(
                    Tokens.AccessorSymbol,
                    "public override");
            }
            else
            {
                context.Template.AddReplacement(
                    Tokens.AccessorSymbol,
                    "public");
            }

            return context.Template.Render();
        }

        private void AddEncodingIdReplacements(IWriteContext context, DataTypeDesign dataType)
        {
            Dictionary<string, string> encodings = new()
            {
                { Tokens.BinaryEncodingId,
                    CoreUtils.Format("{0}_Encoding_DefaultBinary", dataType.SymbolicName.Name) },
                { Tokens.XmlEncodingId,
                    CoreUtils.Format("{0}_Encoding_DefaultXml", dataType.SymbolicName.Name) }
            };
            foreach (KeyValuePair<string, string> kv in encodings)
            {
                // bool isEncodingPartOfModel = m_context.ModelDesign.TryFindNode(
                //     new XmlQualifiedName(kv.Value, dataType.SymbolicName.Namespace),
                //     kv.Key,
                //     "HasEncoding",
                //     out NodeDesign encodingNode);
                bool isEncodingPartOfModel = m_context.ModelDesign.Nodes.Any(x =>
                    x.SymbolicId.Name == kv.Value &&
                    x.SymbolicId.Namespace == dataType.SymbolicName.Namespace);
                if (!isEncodingPartOfModel)
                {
                    context.Template.AddReplacement(
                        kv.Key,
                        "global::Opc.Ua.NodeId.Null");
                }
                else
                {
                    context.Template.AddReplacement(
                        kv.Key,
                        CoreUtils.Format("ObjectIds.{0}", kv.Value));
                }
            }
        }

        private Parameter[] GetFields(DataTypeDesign dataType)
        {
            List<Parameter> fields = [];

            if (dataType.Fields == null)

            {
                return [.. fields];
            }
            foreach (Parameter child in dataType.Fields)
            {
                if (!m_context.ModelDesign.IsExcluded(child))
                {
                    fields.Add(child);
                }
            }

            return [.. fields];
        }

        private List<DataTypeDesign> GetDataTypes()
        {
            List<DataTypeDesign> datatypes = [];
            foreach (NodeDesign node in m_context.ModelDesign.GetNodeDesigns())
            {
                if (node is DataTypeDesign dataTypeDesign)
                {
                    datatypes.Add(dataTypeDesign);
                }
            }
            return datatypes;
        }

        private string? AddXmlInitializerForComplexValue(
            Parameter field,
            ValueRank valueRank,
            DataTypeDesign dataType,
            System.Xml.XmlElement element)
        {
            string? xml = element?.OuterXml;
            if (string.IsNullOrEmpty(xml))
            {
                return null;
            }
            string resourceName = CoreUtils.Format(
                "Values.{0}_{1}",
                dataType.SymbolicId.Name,
                field.Name);
            string uniqueName = resourceName;
            for (int i = 0; i < 1000; i++)
            {
                if (m_initializers.TryAdd(uniqueName, new TextResource(uniqueName, xml)))
                {
                    // Get code to create the variant from the XML resource reference
                    // TODO: Need to remove ambient message context usage here
                    return dataType.GetVariantValueFromXmlAsCode(
                        valueRank,
                        m_context.ModelDesign.TargetNamespace.Value,
                        m_context.ModelDesign.Namespaces,
                        uniqueName,
                        "global::Opc.Ua.AmbientMessageContext.CurrentContext");
                }
                uniqueName = resourceName + i;
            }
            throw new InvalidOperationException(
                $"Unexpected duplicate resource name {resourceName}. " +
                "This happens if more than 1000 resources have the same base name.");
        }

        /// <summary>
        /// Embed all initializers as source code
        /// </summary>
        private Resource? EmbedInitializers()
        {
            if (m_initializers.Count == 0)
            {
                return null;
            }
            var initializers = new ResourceGenerator(m_context);
            return initializers.Embed(
                m_context.ModelDesign.TargetNamespace.Prefix,
                "DataTypes.i",
                internalAccess: true,
                [.. m_initializers.Values]);
        }

        /// <summary>
        /// Determines whether eagerly constructing <paramref name="field"/>
        /// with <c>new T()</c> would recurse without terminating, which
        /// happens when the field's structure type can reach the type that
        /// declares the field. Only such cycle-closing fields are left null;
        /// a field whose structure type merely contains a recursive type of
        /// its own still terminates once that inner cycle is broken.
        /// </summary>
        private static bool IsRecursiveStructureField(Parameter field)
        {
            if (!IsEagerlyConstructedStructure(field) ||
                field.Parent is not DataTypeDesign declaringType)
            {
                return false;
            }
            return CanReach(field.DataTypeNode, declaringType, []);
        }

        /// <summary>
        /// Determines whether default construction of <paramref name="from"/>
        /// re-enters the constructor of <paramref name="target"/>. Because a
        /// constructor runs its base constructors first, reaching any type
        /// derived from <paramref name="target"/> re-enters it as well.
        /// </summary>
        private static bool CanReach(
            DataTypeDesign? from,
            DataTypeDesign target,
            HashSet<XmlQualifiedName> visited)
        {
            if (from?.SymbolicId == null || !visited.Add(from.SymbolicId))
            {
                return false;
            }
            if (IsSameOrDerivedFrom(from, target))
            {
                return true;
            }
            for (TypeDesign? type = from; type != null; type = type.BaseTypeNode)
            {
                if (type is not DataTypeDesign structure ||
                    structure.Fields == null)
                {
                    continue;
                }
                foreach (Parameter declared in structure.Fields)
                {
                    if (IsEagerlyConstructedStructure(declared) &&
                        CanReach(declared.DataTypeNode, target, visited))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Determines whether <paramref name="type"/> is
        /// <paramref name="target"/> or inherits from it.
        /// </summary>
        private static bool IsSameOrDerivedFrom(
            DataTypeDesign type,
            DataTypeDesign target)
        {
            if (target?.SymbolicId == null)
            {
                return false;
            }
            for (TypeDesign? current = type;
                current != null;
                current = current.BaseTypeNode)
            {
                if (target.SymbolicId.Equals(current.SymbolicId))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Determines whether the field is a scalar structure that
        /// <see cref="ModelDesignExtensions.GetValueAsCode"/> initializes with
        /// <c>new T()</c>.
        /// </summary>
        private static bool IsEagerlyConstructedStructure(Parameter field)
        {
            return field?.DataTypeNode != null &&
                field.ValueRank == ValueRank.Scalar &&
                field.DefaultValue == null &&
                field.DataTypeNode.BasicDataType == BasicDataType.UserDefined &&
                !field.DataTypeNode.IsEnumeration;
        }

        private bool WriteEncodeableValueContainer(IWriteContext context)
        {
            var type = (DataTypeDesign)context.Target;
            context.Template.AddReplacement(Tokens.AccessModifier, "public");
            context.Template.AddReplacement(Tokens.NodeClass, type.IsValueType ? "struct" : "class");
            context.Template.AddReplacement(Tokens.ClassName, type.SymbolicName.Name);
            context.Template.AddReplacement(Tokens.AccessorSymbol, type.IsValueType ? "private" : "protected");
            context.Template.AddReplacement(Tokens.BaseClassName, string.Empty);

            // A referenced model may predate the visitor contract. Use its public
            // properties rather than assuming it has a particular generated method.
            var hierarchy = new Stack<DataTypeDesign>();
            for (DataTypeDesign? current = type;
                current?.BasicDataType == BasicDataType.UserDefined;
                current = current.BaseTypeNode as DataTypeDesign)
            {
                hierarchy.Push(current);
                if (current.IsUnion)
                {
                    break;
                }
            }

            var members = new HashSet<string>(StringComparer.Ordinal);
            List<Parameter> values = [];
            string? visitorName = null;
            foreach (DataTypeDesign current in hierarchy)
            {
                foreach (Parameter field in GetFields(current))
                {
                    members.Add(field.GetPropertyName());
                    if (EncodeableValueKind(field) != null)
                    {
                        values.Add(field);
                    }
                }

                // Only same-named types can generate the same helper. Reserve each one
                // before adding derived properties so its suffix matches its declaring model.
                if (values.Count > 0 &&
                    current.SymbolicName.Name == type.SymbolicName.Name &&
                    !current.IsPartOfOpcUaTypesLibrary())
                {
                    visitorName = GetEncodeableValueVisitorName(current.SymbolicName.Name, members.Contains);
                    members.Add(visitorName);
                }
            }
            if (visitorName == null)
            {
                return false;
            }
            context.Template.AddReplacement(Tokens.EncodeableValueVisitor, visitorName);
            context.Template.AddReplacement(
                Tokens.EncodeableValueFields, values, fieldContext => WriteEncodeableValueField(fieldContext, type));
            return context.Template.Render();
        }

        private static string? EncodeableValueKind(Parameter field)
        {
            return IsEncodedAsVariant(field) ? "Variant" : field.DataTypeNode!.BasicDataType switch
            {
                BasicDataType.BaseDataType or BasicDataType.Number or
                    BasicDataType.Integer or BasicDataType.UInteger => "Variant",
                BasicDataType.DataValue => "DataValue",
                BasicDataType.Structure => "ExtensionObject",
                BasicDataType.UserDefined when !field.DataTypeNode.IsEnumeration => "Encodeable",
                BasicDataType.Enumeration when IsConcreteEncodeableMatrix(field) => "Encodeable",
                _ => null
            };
        }

        private TemplateString? WriteEncodeableValueField(ILoadContext context, DataTypeDesign type)
        {
            var field = (Parameter)context.Target;
            var owner = (DataTypeDesign)field.Parent;
            string? condition = null;
            if (owner.IsUnion || field.IsOptional)
            {
                string fields = owner.SymbolicName.AsFullyQualifiedTypeSymbol(m_context.ModelDesign.Namespaces);
                string member = $"{fields}Fields.{field.GetFieldsEnumMemberName()}";
                condition = owner.IsUnion
                    ? $"this.SwitchField == {member}"
                    : $"(this.EncodingMask & (uint){member}) != 0";
            }
            WriteEncodeableValue(
                context.Out,
                EncodeableValueKind(field)!,
                field.Name.AsStringLiteral(),
                ReferenceEquals(type, owner) ? field.GetChildFieldName() : field.GetPropertyName(),
                field.ValueRank == ValueRank.Array,
                !IsEncodedAsVariant(field) && field.ValueRank == ValueRank.OneOrMoreDimensions,
                condition);
            return null;
        }

        private const string kNamespaceTableContextVariable = "namespaceUris";

        /// <summary>
        /// Width of the binary encoding mask of a structure with optional
        /// fields, and therefore the number of optional fields a structure can
        /// carry. See OPC 10000-6 5.2.7.
        /// </summary>
        private const int kEncodingMaskBits = 32;

        private readonly Dictionary<string, Resource> m_initializers = [];
        private readonly IServiceMessageContext m_messageContext;
        private readonly IGeneratorContext m_context;
        private readonly Microsoft.Extensions.Logging.ILogger m_logger;
    }
}
