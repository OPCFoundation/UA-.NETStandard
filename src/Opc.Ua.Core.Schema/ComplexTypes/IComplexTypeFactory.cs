// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua
{
    /// <summary>
    /// Optional support for rolling back a type that could not be registered.
    /// Decorators should forward both calls to the factory that created the builder.
    /// </summary>
    public interface IDiscardableTypeFactory : IComplexTypeFactory
    {
        /// <summary>
        /// Finish the pending emission after the loader registers the type. A later
        /// failed attempt with the same browse name must not discard this type.
        /// </summary>
        void CommitType(QualifiedName name, IEncodeableType type);

        /// <summary>
        /// Exclude the abandoned emission from <see cref="IComplexTypeFactory.GetTypes"/>
        /// and allow another attempt with the same name.
        /// </summary>
        /// <param name="name">The browse name passed to the builder.</param>
        /// <param name="type">The emitted type, or null if emission threw before returning it.</param>
        void DiscardType(QualifiedName name, IEncodeableType? type);
    }

    /// <summary>
    /// Factory class for the complex type builder.
    /// </summary>
    public interface IComplexTypeFactory
    {
        /// <summary>
        /// Create a new type builder instance for this factory.
        /// </summary>
        IComplexTypeBuilder Create(
            string targetNamespace,
            int targetNamespaceIndex,
            string? moduleName = null);

        /// <summary>
        /// Types defined in the factory.
        /// </summary>
        IReadOnlyList<IType> GetTypes();
    }

    /// <summary>
    /// Interface to dynamically build custom
    /// enum types and structured types.
    /// </summary>
    public interface IComplexTypeBuilder
    {
        /// <summary>
        /// Target namespace information.
        /// </summary>
        string TargetNamespace { get; }

        /// <summary>
        /// Target namespace index.
        /// </summary>
        int TargetNamespaceIndex { get; }

        /// <summary>
        /// Create an enum type from an EnumDefinition in an ExtensionObject.
        /// Available since OPC UA V1.04 in the DataTypeDefinition attribute.
        /// </summary>
        IEnumeratedType AddEnumType(
            QualifiedName typeName,
            EnumDefinition enumDefinition);

        /// <summary>
        /// Create a complex type from a StructureDefinition.
        /// Available since OPC UA V1.04 in the DataTypeDefinition attribute.
        /// </summary>
        IComplexTypeFieldBuilder AddStructuredType(
            QualifiedName name,
            StructureDefinition structureDefinition);

        /// <summary>
        /// Create an OptionSet type for a concrete sub-type of the
        /// abstract <c>OptionSet</c> DataType. The wire format is the
        /// inherited <c>Value</c>/<c>ValidBits</c> ByteStrings; the
        /// <paramref name="enumDefinition"/> names the bits and is
        /// either obtained from the DataTypeDefinition attribute or
        /// synthesized from the <c>OptionSetValues</c> property.
        /// </summary>
        IEncodeableType AddOptionSetType(
            QualifiedName typeName,
            ExpandedNodeId typeId,
            ExpandedNodeId binaryEncodingId,
            ExpandedNodeId xmlEncodingId,
            EnumDefinition enumDefinition);
    }

    /// <summary>
    /// Interface to build property fields.
    /// </summary>
    public interface IComplexTypeFieldBuilder
    {
        /// <summary>
        /// Build the StructureTypeId attribute for a complex type.
        /// </summary>
        void AddTypeIdAttribute(
            ExpandedNodeId complexTypeId,
            ExpandedNodeId binaryEncodingId,
            ExpandedNodeId xmlEncodingId);

        /// <summary>
        /// Add a field of a class with get and set.
        /// </summary>
        void AddField(
            StructureField field,
            IType? fieldType,
            int order,
            bool allowSubTypes);

        /// <summary>
        /// The type of the structure of the field.
        /// </summary>
        IEncodeableType GetStructureType();

        /// <summary>
        /// Finish the type creation and returns the new type.
        /// </summary>
        IEncodeableType CreateType();
    }
}
