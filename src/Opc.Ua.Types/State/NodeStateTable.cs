// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.IO;
using System.Text;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Creates the node states of a model from a table that the source
    /// generator writes, instead of from one generated method for each node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This type is infrastructure for generated code and is not meant to be
    /// used directly. Every record of the table describes what one node
    /// factory does: the attributes, references and children that it assigns.
    /// Because one loader reads all records, there is almost no code to
    /// compile when a server creates its address space.
    /// </para>
    /// <para>
    /// The generated subclass supplies the table and the parts that only
    /// generated code can express: the constructors of the typed state
    /// classes, and values that have no table representation.
    /// </para>
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract partial class NodeStateTable
    {
        /// <summary>
        /// The version of the table format that this loader reads. A change
        /// that a previous loader cannot read needs a new version, and this
        /// loader must then still read the previous ones: a table is part of
        /// the assembly of its model, which can be older than this assembly.
        /// </summary>
        public const int FormatVersion = 1;

        /// <summary>
        /// The table. The bytes are UTF-8 text so that they can be written as
        /// a string literal, see the remarks of <see cref="Reader"/>.
        /// </summary>
        protected abstract ReadOnlySpan<byte> Data { get; }

        /// <summary>
        /// Constructs the state object of an Object, Variable or Method.
        /// </summary>
        /// <param name="index">The class index of the record.</param>
        /// <param name="parent">The parent of the new node.</param>
        protected abstract NodeState CreateState(int index, NodeState? parent);

        /// <summary>
        /// Creates a value that the table does not store.
        /// </summary>
        /// <param name="index">The value index of the record.</param>
        /// <param name="context">The system context.</param>
        protected abstract Variant CreateValue(int index, ISystemContext context);

        /// <summary>
        /// Stores a child in the typed property of its parent, for a child that
        /// the parent cannot find by its browse name because another child has
        /// the same one. A model without such children does not override this.
        /// </summary>
        /// <param name="index">The setter index of the child.</param>
        /// <param name="context">The system context.</param>
        /// <param name="parent">The parent.</param>
        /// <param name="child">The child.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The table has no setter with the index.
        /// </exception>
        protected virtual void SetChild(
            int index,
            ISystemContext context,
            NodeState parent,
            BaseInstanceState child)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        /// <summary>
        /// Creates the predefined nodes of the model.
        /// </summary>
        /// <param name="nodes">The collection the nodes are added to.</param>
        /// <param name="context">The system context.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="nodes"/> or <paramref name="context"/> is null.
        /// </exception>
        public void AddNodes(NodeStateCollection nodes, ISystemContext context)
        {
            if (nodes == null)
            {
                throw new ArgumentNullException(nameof(nodes));
            }
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            Header header = GetHeader();
            var reader = new Reader(Data, header.Roots);
            int count = reader.ReadInt32();
            for (int ii = 0; ii < count; ii++)
            {
                int root = reader.ReadInt32();
                NodeState node = Create(context, root >> 1, null, (root & 1) != 0);
                node.CreateAsPredefinedNode(context);
                nodes.Add(node);
            }
        }

        /// <summary>
        /// Creates a node and its children.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="record">The record that describes the node.</param>
        /// <param name="parent">The parent of the new node.</param>
        /// <param name="forInstance">
        /// <c>false</c> creates the declaration in the type, with its
        /// modelling rule and its optional children; <c>true</c> the node of
        /// an instance.
        /// </param>
        /// <param name="browseName">
        /// The browse name of an instance or of the node that fills a
        /// placeholder. Null keeps the declared browse name.
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="context"/> is null.
        /// </exception>
        public NodeState Create(
            ISystemContext context,
            int record,
            NodeState? parent,
            bool forInstance,
            QualifiedName browseName = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            PathCache path = default;
            return CreateNode(context, record, parent, forInstance, browseName, ref path);
        }

        private NodeState CreateNode(
            ISystemContext context,
            int record,
            NodeState? parent,
            bool forInstance,
            QualifiedName browseName,
            ref PathCache parentPath)
        {
            Header header = GetHeader();
            var reader = new Reader(Data, GetRecordOffset(header, record));
            var kind = (RecordKind)reader.ReadInt32();
            var flags = (RecordFlags)reader.ReadUInt64();
            var path = new RecordPath(record, ref reader, flags);

            NodeState node = kind switch
            {
                RecordKind.ObjectType => new BaseObjectTypeState(),
                RecordKind.VariableType => new BaseDataVariableTypeState(),
                RecordKind.ReferenceType => new ReferenceTypeState(),
                RecordKind.DataType => new DataTypeState(),
                RecordKind.View => new ViewState(),
                _ => CreateState(reader.ReadInt32(), parent)
            };

            node.NodeId = ReadNodeId(ref reader, context, out uint numericId);
            if ((flags & RecordFlags.NodeIdOverrides) != 0)
            {
                ReadNodeIdOverrides(ref reader, context, node, forInstance ? parent : null);
            }

            string name = GetString(path.Name);
            ushort browseNamespace = GetNamespaceIndex(reader.ReadInt32(), context);
            string declaredName = (flags & RecordFlags.BrowseName) != 0
                ? GetString(reader.ReadInt32())
                : name;
            LocalizedText displayName = (flags & RecordFlags.DisplayName) != 0
                ? ReadLocalizedText(ref reader, ref path, ref parentPath)
                : default;
            if (!browseName.IsNull)
            {
                node.SymbolicName = browseName.Name!;
                node.BrowseName = browseName;
                node.DisplayName = new LocalizedText(browseName.Name);
                forInstance = true;
            }
            else
            {
                node.SymbolicName = name;
                node.BrowseName = new QualifiedName(declaredName, browseNamespace);
                node.DisplayName = (flags & RecordFlags.DisplayName) != 0
                    ? displayName
                    : new LocalizedText(
                        GetPath(ref path, ref parentPath) + kDisplayNameSuffix,
                        string.Empty,
                        name);
            }

            ReadCommonAttributes(ref reader, context, node, flags, ref path, ref parentPath);

            switch (node)
            {
                case BaseVariableState variable:
                    ReadInstance(ref reader, context, variable, flags, numericId, forInstance);
                    ReadVariable(ref reader, context, variable, flags, ref path, ref parentPath);
                    break;
                case BaseObjectState @object:
                    ReadInstance(ref reader, context, @object, flags, numericId, forInstance);
                    @object.EventNotifier = GetEventNotifier(flags);
                    break;
                case MethodState method:
                    ReadInstance(ref reader, context, method, flags, numericId, forInstance);
                    method.Executable = (flags & RecordFlags.Executable) != 0;
                    method.UserExecutable = (flags & RecordFlags.UserExecutable) != 0;
                    if ((flags & RecordFlags.MethodDeclaration) != 0)
                    {
                        method.MethodDeclarationId = ReadNodeId(ref reader, context, out _);
                    }
                    if ((flags & RecordFlags.ArgumentsFirst) != 0)
                    {
                        ReadMethodArguments(
                            ref reader, context, method, flags, ref path, ref parentPath);
                    }
                    break;
                case BaseTypeState type:
                    ReadType(ref reader, context, type, flags, ref path, ref parentPath);
                    if (!forInstance && type is BaseObjectTypeState or BaseVariableTypeState)
                    {
                        node.IsPartOfTypeHierarchy = true;
                    }
                    break;
                case ViewState view:
                    view.EventNotifier = GetEventNotifier(flags);
                    view.ContainsNoLoops = (flags & RecordFlags.ContainsNoLoops) != 0;
                    break;
            }

            // A role can add a namespace, so the order matters: after the value.
            if ((flags & RecordFlags.RolePermissions) != 0)
            {
                ReadRolePermissions(ref reader, context, node);
            }
            if ((flags & RecordFlags.References) != 0)
            {
                ReadReferences(ref reader, context, node, forInstance);
            }
            if ((flags & RecordFlags.Children) != 0)
            {
                ReadChildren(ref reader, context, node, parent, forInstance, ref path, ref parentPath);
            }
            if ((flags & (RecordFlags.InputArguments | RecordFlags.OutputArguments)) != 0 &&
                (flags & RecordFlags.ArgumentsFirst) == 0)
            {
                ReadMethodArguments(
                    ref reader, context, (MethodState)node, flags, ref path, ref parentPath);
            }
            if (!forInstance && (flags & RecordFlags.OptionalChildren) != 0)
            {
                ReadChildren(ref reader, context, node, parent, forInstance, ref path, ref parentPath);
            }

            if ((flags & RecordFlags.Instance) != 0 &&
                !browseName.IsNull &&
                context.NodeIdFactory != null)
            {
                NodeId previousNodeId = context.AssignInstanceNodeId(node);
                context.AssignInstanceChildNodeIds(node, previousNodeId);
            }
            return node;
        }

        private void ReadNodeIdOverrides(
            ref Reader reader,
            ISystemContext context,
            NodeState node,
            NodeState? parent)
        {
            bool assigned = false;
            int count = reader.ReadInt32();
            for (int ii = 0; ii < count; ii++)
            {
                if (parent == null || assigned)
                {
                    SkipNodeId(ref reader);
                    SkipNodeId(ref reader);
                    continue;
                }
                assigned = parent.NodeId.Equals(ReadNodeId(ref reader, context, out _));
                if (assigned)
                {
                    node.NodeId = ReadNodeId(ref reader, context, out _);
                }
                else
                {
                    SkipNodeId(ref reader);
                }
            }
        }

        private void ReadCommonAttributes(
            ref Reader reader,
            ISystemContext context,
            NodeState node,
            RecordFlags flags,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            if ((flags & RecordFlags.Description) != 0)
            {
                node.Description = ReadLocalizedText(ref reader, ref path, ref parentPath);
            }
            uint writeMask = 0;
            uint userWriteMask = 0;
            if ((flags & RecordFlags.WriteMasks) != 0)
            {
                writeMask = reader.ReadUInt32();
                userWriteMask = reader.ReadUInt32();
            }
            node.WriteMask = (AttributeWriteMask)writeMask;
            node.UserWriteMask = (AttributeWriteMask)userWriteMask;
            if ((flags & RecordFlags.ReleaseStatus) != 0)
            {
                node.ReleaseStatus = (Export.ReleaseStatus)reader.ReadInt32();
            }
            if ((flags & RecordFlags.Categories) != 0)
            {
                string[] categories = new string[reader.ReadInt32()];
                for (int ii = 0; ii < categories.Length; ii++)
                {
                    categories[ii] = GetString(reader.ReadInt32());
                }
                node.Categories = categories;
            }
            if ((flags & RecordFlags.Specification) != 0)
            {
                node.Specification = GetString(reader.ReadInt32());
            }
            if ((flags & RecordFlags.AccessRestrictions) != 0)
            {
                node.AccessRestrictions = (AccessRestrictionType)reader.ReadInt32();
            }
        }

        private void ReadRolePermissions(ref Reader reader, ISystemContext context, NodeState node)
        {
            var permissions = new RolePermissionType[reader.ReadInt32()];
            for (int ii = 0; ii < permissions.Length; ii++)
            {
                permissions[ii] = new RolePermissionType
                {
                    // A role can belong to a namespace the server does not know yet.
                    RoleId = ReadNodeId(ref reader, context, out _, appendNamespace: true),
                    Permissions = reader.ReadUInt32()
                };
            }
            // The node is new: no permission check has seen it, so its
            // permissions are initialized instead of set, which would
            // retire all cached permission verdicts of the server.
            node.InitializeRolePermissions(permissions, default);
        }

        private void ReadInstance(
            ref Reader reader,
            ISystemContext context,
            BaseInstanceState instance,
            RecordFlags flags,
            uint numericId,
            bool forInstance)
        {
            if ((flags & RecordFlags.NumericId) != 0)
            {
                instance.NumericId = reader.ReadUInt32();
            }
            else if ((flags & RecordFlags.Instance) == 0)
            {
                instance.NumericId = numericId;
            }
            if (instance is not MethodState)
            {
                instance.TypeDefinitionId = ReadNodeId(ref reader, context, out _);
            }
            instance.ReferenceTypeId = ReadNodeId(ref reader, context, out _);
            if ((flags & RecordFlags.ModellingRule) != 0)
            {
                uint modellingRule = reader.ReadUInt32();
                if (!forInstance || (flags & RecordFlags.ModellingRuleAlways) != 0)
                {
                    instance.ModellingRuleId = new NodeId(modellingRule);
                }
            }
        }

        private void ReadVariable(
            ref Reader reader,
            ISystemContext context,
            BaseVariableState variable,
            RecordFlags flags,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            variable.DataType = ReadNodeId(ref reader, context, out _);
            variable.ValueRank = (flags & RecordFlags.ValueRank) != 0
                ? reader.ReadSigned()
                : ValueRanks.Scalar;
            if ((flags & RecordFlags.ArrayDimensions) != 0)
            {
                variable.ArrayDimensions = ReadArrayDimensions(ref reader);
            }
            byte accessLevel = AccessLevels.CurrentRead;
            byte userAccessLevel = accessLevel;
            if ((flags & RecordFlags.AccessLevels) != 0)
            {
                accessLevel = (byte)reader.ReadInt32();
                userAccessLevel = (byte)reader.ReadInt32();
            }
            variable.AccessLevel = accessLevel;
            variable.UserAccessLevel = userAccessLevel;
            variable.MinimumSamplingInterval = (flags & RecordFlags.MinimumSamplingInterval) != 0
                ? reader.ReadSigned()
                : 0;
            variable.Historizing = (flags & RecordFlags.Historizing) != 0;
            variable.WrappedValue = ReadValue(ref reader, context, ref path, ref parentPath);
        }

        private void ReadType(
            ref Reader reader,
            ISystemContext context,
            BaseTypeState type,
            RecordFlags flags,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            type.SuperTypeId = ReadNodeId(ref reader, context, out _);
            type.IsAbstract = (flags & RecordFlags.IsAbstract) != 0;
            switch (type)
            {
                case BaseVariableTypeState variableType:
                    variableType.DataType = ReadNodeId(ref reader, context, out _);
                    variableType.ValueRank = (flags & RecordFlags.ValueRank) != 0
                        ? reader.ReadSigned()
                        : ValueRanks.Scalar;
                    if ((flags & RecordFlags.ArrayDimensions) != 0)
                    {
                        variableType.ArrayDimensions = ReadArrayDimensions(ref reader);
                    }
                    variableType.WrappedValue =
                        ReadValue(ref reader, context, ref path, ref parentPath);
                    break;
                case ReferenceTypeState referenceType:
                    referenceType.Symmetric = (flags & RecordFlags.Symmetric) != 0;
                    if ((flags & RecordFlags.InverseName) != 0)
                    {
                        referenceType.InverseName =
                            ReadLocalizedText(ref reader, ref path, ref parentPath);
                    }
                    break;
                case DataTypeState dataType:
                    dataType.DataTypeDefinition = (flags & RecordFlags.DataTypeDefinition) != 0
                        ? new ExtensionObject(
                            ReadDataTypeDefinition(ref reader, context, ref path, ref parentPath))
                        : ExtensionObject.Null;
                    break;
            }
        }

        private void ReadReferences(
            ref Reader reader,
            ISystemContext context,
            NodeState node,
            bool forInstance)
        {
            int count = reader.ReadInt32();
            for (int ii = 0; ii < count; ii++)
            {
                var flags = (ReferenceFlags)reader.ReadInt32();
                if (forInstance && (flags & ReferenceFlags.DeclarationOnly) != 0)
                {
                    SkipNodeId(ref reader);
                    SkipNodeId(ref reader);
                    continue;
                }
                NodeId referenceTypeId = ReadNodeId(ref reader, context, out _);
                node.AddReference(
                    referenceTypeId,
                    (flags & ReferenceFlags.IsInverse) != 0,
                    ReadNodeId(ref reader, context, out _));
            }
        }

        private void ReadChildren(
            ref Reader reader,
            ISystemContext context,
            NodeState node,
            NodeState? parent,
            bool forInstance,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            var childPath = new PathCache(path.Record);
            int count = reader.ReadInt32();
            for (int ii = 0; ii < count; ii++)
            {
                var flags = (ChildFlags)reader.ReadInt32();
                int record = reader.ReadInt32();
                string? slot = (flags & ChildFlags.SlotName) != 0
                    ? GetString(reader.ReadInt32())
                    : null;
                int setter = (flags & ChildFlags.Setter) != 0 ? reader.ReadInt32() : -1;
                bool childForInstance = forInstance || (flags & ChildFlags.ForInstance) != 0;
                if ((flags & ChildFlags.WellKnownInstances) != 0)
                {
                    // The well-known instance that is created here can declare
                    // the child with identifiers of its own.
                    bool found = false;
                    int alternatives = reader.ReadInt32();
                    for (int jj = 0; jj < alternatives; jj++)
                    {
                        if (found || !childForInstance || parent == null)
                        {
                            SkipNodeId(ref reader);
                            reader.ReadInt32();
                            continue;
                        }
                        found = parent.NodeId.Equals(ReadNodeId(ref reader, context, out _));
                        int alternative = reader.ReadInt32();
                        if (found)
                        {
                            record = alternative;
                        }
                    }
                }
                if (!forInstance && (flags & ChildFlags.InstanceOnly) != 0)
                {
                    continue;
                }

                if (childPath.Path == null && parentPath.Path != null)
                {
                    // Every child needs the path for its texts: resolve it
                    // from the known path of the parent just once.
                    childPath.Path = GetPath(ref path, ref parentPath);
                }
                var child = (BaseInstanceState)CreateNode(
                    context, record, node, childForInstance, default, ref childPath);
                if (setter >= 0)
                {
                    SetChild(setter, context, node, child);
                }
                else if ((flags & ChildFlags.Slot) != 0)
                {
                    node.SetExplicitlyDefinedChild(context, slot ?? child.BrowseName.Name!, child);
                }
                else
                {
                    node.AddChild(child);
                }
            }
        }

        private void ReadMethodArguments(
            ref Reader reader,
            ISystemContext context,
            MethodState method,
            RecordFlags flags,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            if ((flags & RecordFlags.InputArguments) != 0)
            {
                ReadMethodArguments(
                    ref reader,
                    context,
                    method.CreateOrReplaceInputArguments(context, null, assignInstanceNodeIds: false),
                    BrowseNames.InputArguments,
                    ref path,
                    ref parentPath);
            }
            if ((flags & RecordFlags.OutputArguments) != 0)
            {
                ReadMethodArguments(
                    ref reader,
                    context,
                    method.CreateOrReplaceOutputArguments(context, null, assignInstanceNodeIds: false),
                    BrowseNames.OutputArguments,
                    ref path,
                    ref parentPath);
            }
        }

        private void ReadMethodArguments(
            ref Reader reader,
            ISystemContext context,
            PropertyState<ArrayOf<Argument>> property,
            string browseName,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            if (reader.ReadInt32() != 0)
            {
                // No record describes the property: it is created here.
                property.SymbolicName = browseName;
                property.BrowseName = QualifiedName.From(browseName);
                property.DisplayName = new LocalizedText(browseName);
                property.TypeDefinitionId = VariableTypeIds.PropertyType;
                property.ReferenceTypeId = ReferenceTypeIds.HasProperty;
                property.ModellingRuleId = new NodeId(Objects.ModellingRule_Mandatory);
                property.DataType = DataTypeIds.Argument;
                property.ValueRank = ValueRanks.OneDimension;
                property.ArrayDimensions = ArrayOf.Wrapped(0u);
            }
            property.Value = ReadArguments(ref reader, context, ref path, ref parentPath);
        }

        private ArrayOf<Argument> ReadArguments(
            ref Reader reader,
            ISystemContext context,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            var arguments = new Argument[reader.ReadInt32()];
            for (int ii = 0; ii < arguments.Length; ii++)
            {
                var flags = (FieldFlags)reader.ReadInt32();
                arguments[ii] = new Argument
                {
                    Name = GetString(reader.ReadInt32()),
                    DataType = ReadNodeId(ref reader, context, out _),
                    ValueRank = reader.ReadSigned(),
                    ArrayDimensions = (flags & FieldFlags.ArrayDimensions) != 0
                        ? ReadArrayDimensions(ref reader)
                        : default,
                    Description = ReadLocalizedText(ref reader, ref path, ref parentPath)
                };
            }
            return ArrayOf.ToArrayOf(arguments);
        }

        private DataTypeDefinition ReadDataTypeDefinition(
            ref Reader reader,
            ISystemContext context,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            var kind = (DefinitionKind)reader.ReadInt32();
            if (kind != DefinitionKind.Structure)
            {
                var enumFields = new EnumField[reader.ReadInt32()];
                for (int ii = 0; ii < enumFields.Length; ii++)
                {
                    enumFields[ii] = new EnumField
                    {
                        Name = GetString(reader.ReadInt32()),
                        DisplayName = ReadLocalizedText(ref reader, ref path, ref parentPath),
                        Value = reader.ReadSigned64(),
                        Description = ReadLocalizedText(ref reader, ref path, ref parentPath)
                    };
                }
                return new EnumDefinition
                {
                    IsOptionSet = kind == DefinitionKind.OptionSet,
                    Fields = enumFields
                };
            }

            NodeId baseDataType = ReadNodeId(ref reader, context, out _);
            var structureType = (StructureType)reader.ReadInt32();
            int firstExplicitFieldIndex = reader.ReadInt32();
            var fields = new StructureField[reader.ReadInt32()];
            for (int ii = 0; ii < fields.Length; ii++)
            {
                var flags = (FieldFlags)reader.ReadInt32();
                fields[ii] = new StructureField
                {
                    Name = GetString(reader.ReadInt32()),
                    DataType = ReadNodeId(ref reader, context, out _),
                    ValueRank = reader.ReadSigned(),
                    ArrayDimensions = (flags & FieldFlags.ArrayDimensions) != 0
                        ? ReadArrayDimensions(ref reader)
                        : default,
                    IsOptional = (flags & FieldFlags.IsOptional) != 0,
                    Description = ReadLocalizedText(ref reader, ref path, ref parentPath)
                };
            }
            return new StructureDefinition
            {
                BaseDataType = baseDataType,
                StructureType = structureType,
                FirstExplicitFieldIndex = firstExplicitFieldIndex,
                Fields = fields
            };
        }

        private Variant ReadValue(
            ref Reader reader,
            ISystemContext context,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            var kind = (ValueKind)reader.ReadInt32();
            switch (kind)
            {
                case ValueKind.Null:
                    return Variant.Null;
                case ValueKind.Generated:
                    return CreateValue(reader.ReadInt32(), context);
                case ValueKind.False:
                    return Variant.From(false);
                case ValueKind.True:
                    return Variant.From(true);
                case ValueKind.SByte:
                    return Variant.From((sbyte)reader.ReadSigned());
                case ValueKind.Byte:
                    return Variant.From((byte)reader.ReadInt32());
                case ValueKind.Int16:
                    return Variant.From((short)reader.ReadSigned());
                case ValueKind.UInt16:
                    return Variant.From((ushort)reader.ReadInt32());
                case ValueKind.Int32:
                    return Variant.From(reader.ReadSigned());
                case ValueKind.UInt32:
                    return Variant.From(reader.ReadUInt32());
                case ValueKind.Int64:
                    return Variant.From(reader.ReadSigned64());
                case ValueKind.UInt64:
                    return Variant.From(reader.ReadUInt64());
                case ValueKind.Arguments:
                    return Variant.FromStructure(
                        ReadArguments(ref reader, context, ref path, ref parentPath));
                case ValueKind.LocalizedTexts:
                    ReadValueNamespaces(ref reader, context);
                    var texts = new LocalizedText[reader.ReadInt32()];
                    for (int ii = 0; ii < texts.Length; ii++)
                    {
                        texts[ii] = ReadPlainText(ref reader);
                    }
                    return Variant.From(ArrayOf.ToArrayOf(texts));
                case ValueKind.EnumValues:
                    ReadValueNamespaces(ref reader, context);
                    var values = new ExtensionObject[reader.ReadInt32()];
                    for (int ii = 0; ii < values.Length; ii++)
                    {
                        var value = new EnumValueType
                        {
                            Value = reader.ReadSigned64(),
                            DisplayName = ReadPlainText(ref reader),
                            Description = ReadPlainText(ref reader)
                        };
                        values[ii] = new ExtensionObject(value.XmlEncodingId, value);
                    }
                    return Variant.From(ArrayOf.ToArrayOf(values));
                default:
                    throw new InvalidDataException(CoreUtils.Format(
                        "Record {0} of {1} has a value of the unknown kind {2}.",
                        path.Record,
                        GetType().FullName,
                        kind));
            }
        }

        /// <summary>
        /// Adds the namespaces of a value to the namespace table, as decoding
        /// its XML does.
        /// </summary>
        private void ReadValueNamespaces(ref Reader reader, ISystemContext context)
        {
            int count = reader.ReadInt32();
            for (int ii = 0; ii < count; ii++)
            {
                GetNamespaceIndex(reader.ReadInt32(), context);
            }
        }

        private static byte GetEventNotifier(RecordFlags flags)
        {
            return (flags & RecordFlags.SubscribeToEvents) != 0
                ? EventNotifiers.SubscribeToEvents
                : EventNotifiers.None;
        }

        private static ArrayOf<uint> ReadArrayDimensions(ref Reader reader)
        {
            uint[] dimensions = new uint[reader.ReadInt32()];
            for (int ii = 0; ii < dimensions.Length; ii++)
            {
                dimensions[ii] = reader.ReadUInt32();
            }
            return dimensions;
        }

        /// <summary>
        /// Reads a text of a value, which has a locale but no translation key.
        /// </summary>
        private LocalizedText ReadPlainText(ref Reader reader)
        {
            int head = reader.ReadInt32();
            if (head == 0)
            {
                return default;
            }
            // Bits 1 and 2 tell an absent locale or text from an empty one.
            string? locale = (head & 2) != 0 ? GetString(reader.ReadInt32()) : null;
            string? text = (head & 4) != 0 ? GetString(reader.ReadInt32()) : null;
            return new LocalizedText(locale, text);
        }

        private LocalizedText ReadLocalizedText(
            ref Reader reader,
            ref RecordPath path,
            ref PathCache parentPath)
        {
            var kind = (TextKind)reader.ReadInt32();
            if (kind == TextKind.Null)
            {
                return LocalizedText.Null;
            }
            string text = GetString(reader.ReadInt32());
            if (kind == TextKind.TextOnly)
            {
                return new LocalizedText(text);
            }
            string key = GetString(reader.ReadInt32());
            if (kind == TextKind.KeyFromPath)
            {
                key = GetPath(ref path, ref parentPath) + key;
            }
            return new LocalizedText(key, string.Empty, text);
        }

        private NodeId ReadNodeId(
            ref Reader reader,
            ISystemContext context,
            out uint numericId,
            bool appendNamespace = false)
        {
            ulong head = reader.ReadUInt64();
            numericId = 0;
            if ((head & 1) == 0)
            {
                numericId = (uint)(head >> 1);
                return new NodeId(numericId);
            }
            var idType = (IdType)((head >> 1) & 3);
            int namespaceUri = (int)(head >> 3);
            ushort namespaceIndex = 0;
            if (appendNamespace)
            {
                namespaceIndex = GetNamespaceIndex(namespaceUri, context);
            }
            else if (namespaceUri != 0)
            {
                string uri = GetString(namespaceUri);
                int index = context.NamespaceUris?.GetIndex(uri) ?? -1;
                if (index < 0)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadNodeIdInvalid,
                        "NamespaceUri ({0}) is not in the namespace table.",
                        uri);
                }
                namespaceIndex = (ushort)index;
            }
            switch (idType)
            {
                case IdType.Numeric:
                    numericId = reader.ReadUInt32();
                    return new NodeId(numericId, namespaceIndex);
                case IdType.String:
                    return new NodeId(GetString(reader.ReadInt32()), namespaceIndex);
                case IdType.Guid:
                    return new NodeId(new Guid(GetString(reader.ReadInt32())), namespaceIndex);
                default:
                    return new NodeId(
                        ByteString.FromBase64(GetString(reader.ReadInt32())),
                        namespaceIndex);
            }
        }

        private static void SkipNodeId(ref Reader reader)
        {
            if ((reader.ReadUInt64() & 1) != 0)
            {
                reader.ReadUInt64();
            }
        }

        /// <summary>
        /// Gets the index of a namespace, and adds the namespace to the table
        /// of the context if it is missing.
        /// </summary>
        private ushort GetNamespaceIndex(int namespaceUri, ISystemContext context)
        {
            return namespaceUri == 0
                ? (ushort)0
                : context.NamespaceUris.GetIndexOrAppend(GetString(namespaceUri));
        }

        /// <summary>
        /// Gets the symbolic path of a node, from which the keys of its texts
        /// are derived.
        /// </summary>
        private string GetPath(ref RecordPath path, ref PathCache parentPath)
        {
            if (path.Path != null)
            {
                return path.Path;
            }
            if (path.Parent < 0)
            {
                // The path does not follow from the parent: it is stored.
                path.Path = GetString(~path.Parent);
                return path.Path;
            }
            if (path.Parent == 0)
            {
                path.Path = GetString(path.Name);
                return path.Path;
            }
            int parent = path.Parent - 1;
            if (parentPath.Record != path.Parent || parentPath.Path == null)
            {
                var reader = new Reader(Data, GetRecordOffset(GetHeader(), parent));
                reader.ReadInt32();
                var flags = (RecordFlags)reader.ReadUInt64();
                var parentRecord = new RecordPath(parent, ref reader, flags);
                PathCache unknown = default;
                parentPath = new PathCache(parent)
                {
                    Path = GetPath(ref parentRecord, ref unknown)
                };
            }
            path.Path = string.Concat(parentPath.Path, "_", GetString(path.Name));
            return path.Path;
        }

        private string GetString(int index)
        {
            if (index == 0)
            {
                return string.Empty;
            }
            string?[] strings = m_strings!;
            string? value = strings[index];
            if (value == null)
            {
                Header header = GetHeader();
                ReadOnlySpan<byte> data = Data;
                var reader = new Reader(data, Reader.ReadOffset(data, header.Strings, index));
                int length = reader.ReadInt32();
#if NET
                value = Encoding.UTF8.GetString(data.Slice(reader.Position, length));
#else
                value = Encoding.UTF8.GetString(data.Slice(reader.Position, length).ToArray());
#endif
                strings[index] = value;
            }
            return value;
        }

        private int GetRecordOffset(Header header, int record)
        {
            if ((uint)record >= (uint)header.RecordCount)
            {
                throw new ArgumentOutOfRangeException(nameof(record));
            }
            return Reader.ReadOffset(Data, header.Records, record);
        }

        private Header GetHeader()
        {
            Header? header = m_header;
            if (header == null)
            {
                header = new Header(Data, GetType());
                m_strings = new string?[header.StringCount];
                m_header = header;
            }
            return header;
        }

        private const string kDisplayNameSuffix = "_DisplayName";
        private string?[]? m_strings;
        private volatile Header? m_header;
    }
}
