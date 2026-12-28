// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using Opc.Ua.SourceGeneration.Templating;
using Opc.Ua.Schema.Model;
using Opc.Ua.Types;
using ChildFlags = Opc.Ua.NodeStateTable.ChildFlags;
using DefinitionKind = Opc.Ua.NodeStateTable.DefinitionKind;
using FieldFlags = Opc.Ua.NodeStateTable.FieldFlags;
using RecordFlags = Opc.Ua.NodeStateTable.RecordFlags;
using RecordKind = Opc.Ua.NodeStateTable.RecordKind;
using RecordWriter = Opc.Ua.SourceGeneration.NodeStateTableWriter.RecordWriter;
using ReferenceFlags = Opc.Ua.NodeStateTable.ReferenceFlags;
using TextDesign = Opc.Ua.Schema.Model.LocalizedText;
using TextKind = Opc.Ua.NodeStateTable.TextKind;
using ValueKind = Opc.Ua.NodeStateTable.ValueKind;

namespace Opc.Ua.SourceGeneration
{
    /// <content>
    /// Writes the nodes as a table (<see cref="NodeStateFormat.Table"/>). A
    /// record of the table describes what the factory of a node does in the
    /// other format, see <see cref="NodeStateTemplates"/>.
    /// </content>
    internal sealed partial class NodeStateGenerator
    {
        private void AddTableReplacements(Template template)
        {
            // Assign the record indexes first: records refer to each other.
            var records = new List<TableRecord>();
            m_tableRecords.Clear();
            Collect(m_instances.Values, isTypeInstance: true);
            Collect(m_nodes.Values, isTypeInstance: false);

            var writer = new NodeStateTableWriter(records.Count);
            foreach (TableRecord record in records)
            {
                writer.SetRecord(record.Index, WriteRecord(writer, record));
            }
            foreach (NodeToGenerate node in m_nodes.Values)
            {
                if (GetInitializerTemplate(node) != null)
                {
                    bool isMethod = node.Design is MethodDesign;
                    string name = node.Design!.SymbolicId.Name;
                    writer.AddRoot(
                        GetRecord(isMethod ? "InstanceOf" + name : name, isTypeInstance: isMethod).Index,
                        forInstance: node.Design is InstanceDesign);
                }
            }

            string text = writer.ToText();
            template.AddReplacement(
                Tokens.ListOfNodeStateFactories,
                records,
                LoadTemplate_TableFactory,
                WriteTemplate_TableFactory);
            template.AddReplacement(
                Tokens.TableData,
                m_context.Options.UseUtf8StringLiterals
                    ? CoreUtils.Format(
                        "\"{0}\"u8",
                        StringLiteralEscaper.AsCSharpStringLiteralContent(text))
                    : CoreUtils.Format(
                        "new byte[] {{ {0} }}",
                        string.Join(",", Encoding.UTF8.GetBytes(text))));
            AddSwitchReplacements(
                template,
                writer.Classes,
                Tokens.ListOfStateClassCases,
                NodeStateTemplates.Table_StatePartCase,
                Tokens.ListOfStateClassMethods,
                NodeStateTemplates.Table_CreateState,
                Tokens.ListOfStateClasses,
                NodeStateTemplates.Table_StateClass);
            AddSwitchReplacements(
                template,
                writer.Values,
                Tokens.ListOfValueCases,
                NodeStateTemplates.Table_ValuePartCase,
                Tokens.ListOfValueMethods,
                NodeStateTemplates.Table_CreateValue,
                Tokens.ListOfValues,
                NodeStateTemplates.Table_ValueCase);
            template.AddReplacement(
                Tokens.ListOfValueFactories,
                NodeStateTemplates.Table_Value,
                writer.Values,
                context =>
                {
                    context.Template.AddReplacement(Tokens.Index, context.Index);
                    context.Template.AddReplacement(Tokens.ValueCode, (string)context.Target);
                    return context.Template.Render();
                });
            IReadOnlyList<string>[] childSetters =
                writer.ChildSetters.Count > 0 ? [writer.ChildSetters] : [];
            template.AddReplacement(
                Tokens.SetChildMethod,
                NodeStateTemplates.Table_SetChild,
                childSetters,
                context =>
                {
                    context.Template.AddReplacement(
                        Tokens.ListOfChildSetters,
                        NodeStateTemplates.Table_ChildSetter,
                        (IReadOnlyList<string>)context.Target,
                        setterContext =>
                        {
                            setterContext.Template.AddReplacement(Tokens.Index, setterContext.Index);
                            setterContext.Template.AddReplacement(
                                Tokens.ChildSetterCode, (string)setterContext.Target);
                            return setterContext.Template.Render();
                        });
                    return context.Template.Render();
                });

            void Collect(IEnumerable<NodeToGenerate> nodes, bool isTypeInstance)
            {
                foreach (NodeToGenerate node in nodes)
                {
                    TemplateString? template = GetFactoryTemplate(node, isTypeInstance);
                    if (template == null)
                    {
                        continue;
                    }
                    string name = node.Design!.SymbolicId.Name;
                    var record = new TableRecord(
                        records.Count,
                        node,
                        isTypeInstance,
                        IsPlaceholder: ReferenceEquals(
                                template, NodeStateTemplates.Create_ChildObject_Placeholder) ||
                            ReferenceEquals(
                                template, NodeStateTemplates.Create_ChildVariable_Placeholder) ||
                            ReferenceEquals(
                                template, NodeStateTemplates.Create_ChildMethod_Placeholder),
                        // Only the instance of a method does not have the
                        // prefix in its symbolic id.
                        isTypeInstance && node.Design is MethodDesign ? "InstanceOf" + name : name);
                    records.Add(record);
                    m_tableRecords.Add((record.Name, isTypeInstance), record);
                }
            }
        }

        /// <summary>
        /// Writes a switch in parts. The runtime compiles a method as a whole,
        /// so one method for all cases would cost the time that the table saves.
        /// </summary>
        private static void AddSwitchReplacements(
            Template template,
            IReadOnlyList<string> expressions,
            string partCasesToken,
            TemplateString partCase,
            string partMethodsToken,
            TemplateString partMethod,
            string casesToken,
            TemplateString caseTemplate)
        {
            var parts = new List<List<(int, string)>>();
            for (int ii = 0; ii < expressions.Count; ii++)
            {
                if (ii % kSwitchSize == 0)
                {
                    parts.Add([]);
                }
                parts[^1].Add((ii, expressions[ii]));
            }
            template.AddReplacement(
                partCasesToken,
                partCase,
                parts,
                context =>
                {
                    context.Template.AddReplacement(Tokens.Index, context.Index);
                    return context.Template.Render();
                });
            template.AddReplacement(
                partMethodsToken,
                partMethod,
                parts,
                context =>
                {
                    context.Template.AddReplacement(Tokens.Index, context.Index);
                    context.Template.AddReplacement(
                        casesToken,
                        caseTemplate,
                        (List<(int, string)>)context.Target,
                        caseContext =>
                        {
                            (int index, string expression) = ((int, string))caseContext.Target;
                            caseContext.Template.AddReplacement(Tokens.Index, index);
                            caseContext.Template.AddReplacement(Tokens.StateClassFactory, expression);
                            return caseContext.Template.Render();
                        });
                    return context.Template.Render();
                });
        }

        private TemplateString? LoadTemplate_TableFactory(ILoadContext context)
        {
            if (context.Target is not TableRecord record)
            {
                return null;
            }
            if (record.IsTypeInstance)
            {
                return NodeStateTemplates.Table_CreateInstance;
            }
            // Code outside the generator can call the factories of a model
            // because they are internal. The standard model has thousands of
            // them, so it gets only those the generated classes call.
            if (m_context.ModelDesign.TargetNamespace.Value == Namespaces.OpcUa &&
                !m_calledFactories.Contains(record.Name))
            {
                return null;
            }
            if (record.IsPlaceholder)
            {
                return NodeStateTemplates.Table_CreatePlaceholder;
            }
            return record.Node.Parent != null
                ? NodeStateTemplates.Table_CreateChild
                : NodeStateTemplates.Table_Create;
        }

        private bool WriteTemplate_TableFactory(IWriteContext context)
        {
            if (context.Target is not TableRecord record)
            {
                return false;
            }
            NodeDesign design = record.Node.Design!;
            context.Template.AddReplacement(Tokens.SymbolicId, record.Name);
            context.Template.AddReplacement(
                Tokens.SymbolicName,
                record.Node.InstanceOf?.Design!.SymbolicName.Name ?? design.SymbolicName.Name);
            context.Template.AddReplacement(Tokens.NodeClass, design.GetNodeClassAsString());
            context.Template.AddReplacement(Tokens.StateClassName, GetStateClassName(design));
            context.Template.AddReplacement(Tokens.Index, record.Index);
            context.Template.AddReplacement(
                Tokens.DefaultValue,
                design is InstanceDesign ? "true" : "false");
            return context.Template.Render();
        }

        private string GetStateClassName(NodeDesign design, bool asFactory = false)
        {
            string targetNamespace = m_context.ModelDesign.TargetNamespace.Value;
            Namespace[] namespaces = m_context.ModelDesign.Namespaces;
            return design switch
            {
                ObjectTypeDesign => "global::Opc.Ua.BaseObjectTypeState",
                VariableTypeDesign => "global::Opc.Ua.BaseDataVariableTypeState",
                ReferenceTypeDesign => "global::Opc.Ua.ReferenceTypeState",
                DataTypeDesign => "global::Opc.Ua.DataTypeState",
                ViewDesign => "global::Opc.Ua.ViewState",
                MethodDesign method => method.GetNodeStateClassName(
                    targetNamespace, namespaces, asFactory: asFactory),
                InstanceDesign instance => instance.GetNodeStateClassName(
                    targetNamespace, namespaces, asFactory: asFactory),
                _ => "global::Opc.Ua.NodeState"
            };
        }

        private TableRecord GetRecord(string name, bool isTypeInstance = false)
        {
            return m_tableRecords.TryGetValue((name, isTypeInstance), out TableRecord? record)
                ? record
                : throw new InvalidOperationException(CoreUtils.Format(
                    "The node {0} is used but not generated.",
                    name));
        }

        private RecordWriter WriteRecord(NodeStateTableWriter table, TableRecord record)
        {
            NodeToGenerate node = record.Node;
            NodeDesign design = node.Design!;
            string name = design.SymbolicName.Name;
            HashSet<ReferenceToGenerate> references = GetReferences(node);
            RecordFlags flags = record.IsTypeInstance ? RecordFlags.Instance : RecordFlags.None;
            var body = new RecordWriter();

            RecordKind kind = design switch
            {
                ObjectTypeDesign => RecordKind.ObjectType,
                VariableTypeDesign => RecordKind.VariableType,
                ReferenceTypeDesign => RecordKind.ReferenceType,
                DataTypeDesign => RecordKind.DataType,
                ViewDesign => RecordKind.View,
                ObjectDesign => RecordKind.Object,
                VariableDesign => RecordKind.Variable,
                MethodDesign => RecordKind.Method,
                _ => throw new InvalidOperationException(CoreUtils.Format(
                    "The node {0} has an unknown node class.",
                    design.SymbolicId.Name))
            };
            if (design is InstanceDesign and not ViewDesign)
            {
                body.Write(table.GetClassIndex(GetStateClassName(design, asFactory: true)));
            }

            // Identity
            WriteNodeId(table, body, design);
            if (node.Parent != null && !record.IsPlaceholder)
            {
                List<(NodeToGenerate Singleton, NodeToGenerate SingletonChild, string)> overrides =
                    FindSingletonChildren(node);
                if (overrides.Count > 0)
                {
                    flags |= RecordFlags.NodeIdOverrides;
                    body.Write(overrides.Count);
                    foreach ((NodeToGenerate singleton, NodeToGenerate child, string _) in overrides)
                    {
                        WriteNodeId(table, body, singleton.Design);
                        WriteNodeId(table, body, child.Design);
                    }
                }
            }
            body.Write(GetNamespaceStringIndex(table, design.SymbolicName.Namespace));
            if (!string.IsNullOrEmpty(design.BrowseName) && design.BrowseName != name)
            {
                flags |= RecordFlags.BrowseName;
                body.Write(table.GetStringIndex(design.BrowseName));
            }
            string path = GetPath(record);
            string displayName = design.DisplayName?.Value?.Trim() ?? string.Empty;
            if (design.DisplayName == null)
            {
                flags |= RecordFlags.DisplayName;
                body.Write((int)TextKind.TextOnly);
                body.Write(table.GetStringIndex(name));
            }
            else if (displayName != name || design.DisplayName.Key != path + kDisplayNameSuffix)
            {
                flags |= RecordFlags.DisplayName;
                WriteText(table, body, path, design.DisplayName.Key, displayName);
            }

            flags |= WriteCommonAttributes(table, body, path, design);

            // Attributes of the node class
            if (design is InstanceDesign instance and not ViewDesign)
            {
                flags |= WriteInstance(table, body, record, instance);
            }
            switch (design)
            {
                case ObjectDesign objectDesign:
                    if (objectDesign.SupportsEvents || HasForwardEventReferences(references))
                    {
                        flags |= RecordFlags.SubscribeToEvents;
                    }
                    break;
                case VariableDesign variable:
                    flags |= WriteVariable(table, body, path, node, variable, references);
                    break;
                case MethodDesign method:
                    flags |= WriteMethod(table, body, path, record, method);
                    break;
                case ViewDesign view:
                    flags |= view.SupportsEvents ? RecordFlags.SubscribeToEvents : 0;
                    flags |= view.ContainsNoLoops ? RecordFlags.ContainsNoLoops : 0;
                    break;
                case TypeDesign type:
                    flags |= WriteType(table, body, path, type);
                    break;
            }

            flags |= WriteRolePermissions(table, body, design);
            if (references.Count > 0)
            {
                flags |= RecordFlags.References;
                body.Write(references.Count);
                foreach (ReferenceToGenerate reference in references)
                {
                    body.Write((int)(
                        (reference.IsInverse ? ReferenceFlags.IsInverse : 0) |
                        (TargetsPlaceholder(reference) ? ReferenceFlags.DeclarationOnly : 0)));
                    WriteNodeId(
                        table,
                        body,
                        FindNode(reference.ReferenceTypeId, "<ReferenceType>"));
                    WriteNodeId(table, body, reference.TargetNode);
                }
            }
            if (WriteChildren(table, body, node, declarationOnly: false))
            {
                flags |= RecordFlags.Children;
            }
            if (design is MethodDesign && !record.IsTypeInstance)
            {
                flags |= WriteMethodArguments(table, body, path, node, (MethodDesign)design);
            }
            if (!record.IsTypeInstance &&
                WriteChildren(table, body, node, declarationOnly: true))
            {
                flags |= RecordFlags.OptionalChildren;
            }

            // The path follows from the parent for almost all nodes.
            int parent = 0;
            if (node.Parent != null &&
                m_tableRecords.TryGetValue(
                    (node.Parent.Design!.SymbolicId.Name, false),
                    out TableRecord? parentRecord) &&
                path == GetPath(parentRecord) + "_" + name)
            {
                parent = parentRecord.Index + 1;
            }
            else if (path != name)
            {
                flags |= RecordFlags.Path;
                parent = table.GetStringIndex(path);
            }
            var result = new RecordWriter();
            result.Write((int)kind);
            result.Write((ulong)flags);
            result.Write(parent);
            result.Write(table.GetStringIndex(name));
            result.Write(body);
            return result;
        }

        /// <summary>
        /// Gets the symbolic path that the keys of the texts of a node start
        /// with.
        /// </summary>
        private static string GetPath(TableRecord record)
        {
            string? key = record.Node.Design!.DisplayName?.Key;
            return key != null &&
                key.Length > kDisplayNameSuffix.Length &&
                key.EndsWith(kDisplayNameSuffix, StringComparison.Ordinal)
                    ? key[..^kDisplayNameSuffix.Length]
                    : record.Node.Design.SymbolicId.Name;
        }

        private RecordFlags WriteCommonAttributes(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            NodeDesign design)
        {
            RecordFlags flags = 0;
            if (design.Description?.Value != null && !design.Description.IsAutogenerated)
            {
                flags |= RecordFlags.Description;
                WriteText(table, body, path, design.Description);
            }
            uint writeMask = design.WriteAccess;
            uint userWriteMask = design.UserWriteAccessSpecified
                ? design.UserWriteAccess
                : design.WriteAccess;
            if (writeMask != 0 || userWriteMask != 0)
            {
                flags |= RecordFlags.WriteMasks;
                body.Write((ulong)writeMask);
                body.Write((ulong)userWriteMask);
            }
            Export.ReleaseStatus releaseStatus = design.ReleaseStatus.ToNodeSetReleaseStatus();
            if (releaseStatus != Export.ReleaseStatus.Released)
            {
                flags |= RecordFlags.ReleaseStatus;
                body.Write((int)releaseStatus);
            }
            if (!string.IsNullOrEmpty(design.Category))
            {
                flags |= RecordFlags.Categories;
                string[] categories = design.Category.Split([',']);
                body.Write(categories.Length);
                foreach (string category in categories)
                {
                    body.Write(table.GetStringIndex(category.Trim()));
                }
            }
            if (design.PartNo != 0)
            {
                flags |= RecordFlags.Specification;
                body.Write(table.GetStringIndex(CoreUtils.Format("Part{0}", design.PartNo)));
            }
            AccessRestrictionType? accessRestrictions =
                design.AccessRestrictions.GetAccessRestrictionsValue(
                    design.AccessRestrictionsSpecified) ??
                design.DefaultAccessRestrictions.GetAccessRestrictionsValue(
                    design.DefaultAccessRestrictionsSpecified);
            if (accessRestrictions != null)
            {
                flags |= RecordFlags.AccessRestrictions;
                body.Write((int)accessRestrictions.Value);
            }
            return flags;
        }

        private RecordFlags WriteRolePermissions(
            NodeStateTableWriter table,
            RecordWriter body,
            NodeDesign design)
        {
            List<RolePermission> rolePermissions = GetRolePermissions(design);
            if (rolePermissions.Count == 0)
            {
                return RecordFlags.None;
            }
            body.Write(rolePermissions.Count);
            foreach (RolePermission permission in rolePermissions)
            {
                ExpandedNodeId roleId = permission.ResolveRoleId(m_context.ModelDesign);
                WriteNodeId(
                    table,
                    body,
                    GetIdentifier(roleId.InnerNodeId),
                    roleId.NamespaceUri!);
                PermissionType permissions = PermissionType.None;
                foreach (PermissionType type in permission.Permission.GetPermissionTypes())
                {
                    permissions |= type;
                }
                body.Write((ulong)permissions);
            }
            return RecordFlags.RolePermissions;
        }

        private RecordFlags WriteInstance(
            NodeStateTableWriter table,
            RecordWriter body,
            TableRecord record,
            InstanceDesign instance)
        {
            RecordFlags flags = 0;
            if (!record.IsTypeInstance)
            {
                uint numericId = instance.FindNumericIdentifier() ?? 0;
                if (instance.GetNodeIdentifier() is uint identifier
                    ? identifier != numericId
                    : numericId != 0)
                {
                    flags |= RecordFlags.NumericId;
                    body.Write((ulong)numericId);
                }
            }
            if (instance is not MethodDesign)
            {
                WriteNodeId(table, body, instance.TypeDefinitionNode);
            }
            WriteNodeId(table, body, FindNode(instance.ReferenceType, "<ReferenceType>"));

            uint? modellingRule = record.IsTypeInstance && instance is not VariableDesign
                ? null
                : GetModellingRuleId(GetEffectiveModellingRule(record.Node, instance));
            if (modellingRule != null)
            {
                flags |= RecordFlags.ModellingRule;
                if (instance is VariableDesign && (record.IsTypeInstance || record.IsPlaceholder))
                {
                    flags |= RecordFlags.ModellingRuleAlways;
                }
                body.Write((ulong)modellingRule.Value);
            }
            return flags;
        }

        private RecordFlags WriteVariable(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            NodeToGenerate node,
            VariableDesign variable,
            HashSet<ReferenceToGenerate> references)
        {
            WriteNodeId(table, body, GetDataType(variable));
            RecordFlags flags = WriteDimensions(body, variable.ValueRank, variable.ArrayDimensions);
            byte accessLevel = variable.GetAccessLevelValue();
            byte userAccessLevel = variable.GetUserAccessLevelValue();
            if (accessLevel != AccessLevels.CurrentRead || userAccessLevel != AccessLevels.CurrentRead)
            {
                flags |= RecordFlags.AccessLevels;
                body.Write(accessLevel);
                body.Write(userAccessLevel);
            }
            if (variable.MinimumSamplingInterval != 0)
            {
                flags |= RecordFlags.MinimumSamplingInterval;
                body.WriteSigned(variable.MinimumSamplingInterval);
            }
            if (variable.Historizing)
            {
                flags |= RecordFlags.Historizing;
            }

            switch (GetArgumentValue(node, variable))
            {
                case Parameter[] parameters:
                    body.Write((int)ValueKind.Arguments);
                    WriteArguments(table, body, path, parameters);
                    break;
                case IList<Argument> arguments:
                    // The parameter that is packed into the Argument value
                    body.Write((int)ValueKind.Arguments);
                    WriteArguments(table, body, path, [.. arguments.Select(a => (Parameter)a.Value!)]);
                    break;
                default:
                    WriteValue(
                        table,
                        body,
                        variable,
                        onComplexValue => GetValueAsCode(variable, references, onComplexValue));
                    break;
            }
            return flags;
        }

        private static RecordFlags WriteDimensions(
            RecordWriter body,
            ValueRank valueRank,
            string arrayDimensions)
        {
            RecordFlags flags = 0;
            int rank = valueRank.GetValueRankValue(arrayDimensions);
            if (rank != ValueRanks.Scalar)
            {
                flags |= RecordFlags.ValueRank;
                body.WriteSigned(rank);
            }
            uint[]? dimensions = valueRank.GetArrayDimensionsValue(arrayDimensions);
            if (dimensions != null)
            {
                flags |= RecordFlags.ArrayDimensions;
                WriteArrayDimensions(body, dimensions);
            }
            return flags;
        }

        private static void WriteArrayDimensions(RecordWriter body, uint[] dimensions)
        {
            body.Write(dimensions.Length);
            foreach (uint dimension in dimensions)
            {
                body.Write((ulong)dimension);
            }
        }

        private RecordFlags WriteMethod(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            TableRecord record,
            MethodDesign method)
        {
            RecordFlags flags = 0;
            if (!method.NonExecutable)
            {
                flags |= RecordFlags.Executable;
            }
            if (method.UserExecutableSpecified ? method.UserExecutable : !method.NonExecutable)
            {
                flags |= RecordFlags.UserExecutable;
            }
            MethodDesign? declaration = GetMethodDeclaration(method);
            if (declaration != null)
            {
                flags |= RecordFlags.MethodDeclaration;
                WriteNodeId(table, body, declaration);
            }
            if (record.IsTypeInstance)
            {
                RecordFlags arguments = WriteMethodArguments(table, body, path, record.Node, method);
                if (arguments != 0)
                {
                    flags |= arguments | RecordFlags.ArgumentsFirst;
                }
            }
            return flags;
        }

        private RecordFlags WriteMethodArguments(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            NodeToGenerate node,
            MethodDesign method)
        {
            RecordFlags flags = 0;
            if (CreatesMethodArguments(
                node, BrowseNames.InputArguments, method.InputArguments, out bool hasChild))
            {
                flags |= RecordFlags.InputArguments;
                body.Write(!hasChild);
                WriteArguments(table, body, path, method.InputArguments);
            }
            if (CreatesMethodArguments(
                node, BrowseNames.OutputArguments, method.OutputArguments, out hasChild))
            {
                flags |= RecordFlags.OutputArguments;
                body.Write(!hasChild);
                WriteArguments(table, body, path, method.OutputArguments);
            }
            return flags;
        }

        private void WriteArguments(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            Parameter[] arguments)
        {
            body.Write(arguments.Length);
            foreach (Parameter argument in arguments)
            {
                WriteField(
                    table,
                    body,
                    path,
                    argument,
                    FindNode(argument.DataType, "<DataType>"),
                    argument.ValueRank.GetValueRankValue(argument.ArrayDimensions),
                    argument.ValueRank.GetArrayDimensionsValue(argument.ArrayDimensions),
                    isOptional: false);
            }
        }

        private void WriteField(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            Parameter field,
            NodeDesign? dataType,
            int valueRank,
            uint[]? arrayDimensions,
            bool isOptional)
        {
            body.Write((int)(
                (arrayDimensions != null ? FieldFlags.ArrayDimensions : 0) |
                (isOptional ? FieldFlags.IsOptional : 0)));
            body.Write(table.GetStringIndex(field.Name));
            WriteNodeId(table, body, dataType);
            body.WriteSigned(valueRank);
            if (arrayDimensions != null)
            {
                WriteArrayDimensions(body, arrayDimensions);
            }
            WriteFieldDescription(table, body, path, field);
        }

        private static void WriteFieldDescription(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            Parameter field)
        {
            if (field.Description?.Value == null || field.Description.IsAutogenerated)
            {
                body.Write((int)TextKind.Null);
            }
            else
            {
                WriteText(table, body, path, field.Description);
            }
        }

        private RecordFlags WriteType(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            TypeDesign type)
        {
            WriteNodeId(table, body, type.BaseTypeNode);
            RecordFlags flags = type.IsAbstract ? RecordFlags.IsAbstract : 0;
            switch (type)
            {
                case VariableTypeDesign variableType:
                    WriteNodeId(table, body, GetDataType(variableType));
                    flags |= WriteDimensions(
                        body, variableType.ValueRank, variableType.ArrayDimensions);
                    WriteValue(
                        table,
                        body,
                        variableType,
                        onComplexValue => GetValueAsCode(variableType, onComplexValue));
                    break;
                case ReferenceTypeDesign referenceType:
                    if (referenceType.Symmetric)
                    {
                        flags |= RecordFlags.Symmetric;
                    }
                    else if (referenceType.InverseName?.Value != null)
                    {
                        flags |= RecordFlags.InverseName;
                        WriteText(table, body, path, referenceType.InverseName);
                    }
                    break;
                case DataTypeDesign dataType:
                    if (WriteDataTypeDefinition(table, body, path, dataType))
                    {
                        flags |= RecordFlags.DataTypeDefinition;
                    }
                    break;
            }
            return flags;
        }

        private bool WriteDataTypeDefinition(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            DataTypeDesign dataType)
        {
            if (dataType.BasicDataType == BasicDataType.Enumeration && dataType.IsEnumeration)
            {
                Parameter[] enumFields = DataTypeGenerator.GetEnumDefinitionFields(dataType);
                body.Write((int)(dataType.IsOptionSet
                    ? DefinitionKind.OptionSet
                    : DefinitionKind.Enumeration));
                body.Write(enumFields.Length);
                foreach (Parameter field in enumFields)
                {
                    body.Write(table.GetStringIndex(field.Name));
                    if (field.Name == null)
                    {
                        body.Write((int)TextKind.Null);
                    }
                    else
                    {
                        WriteText(table, body, path, string.Empty, field.Name.Trim());
                    }
                    body.WriteSigned(DataTypeGenerator.GetEnumDefinitionValue(dataType, field));
                    WriteFieldDescription(table, body, path, field);
                }
                return true;
            }
            if (dataType.BasicDataType != BasicDataType.UserDefined || !dataType.IsStructure)
            {
                return false;
            }

            var fields = new List<Parameter>();
            StructureType structureType = DataTypeGenerator.GetStructureDefinition(
                dataType,
                fields,
                out int firstExplicitFieldIndex);
            body.Write((int)DefinitionKind.Structure);
            WriteNodeId(table, body, dataType.BaseTypeNode);
            body.Write((int)structureType);
            body.Write(firstExplicitFieldIndex);
            body.Write(fields.Count);
            foreach (Parameter field in fields)
            {
                bool isVariant = DataTypeGenerator.IsEncodedAsVariant(field);
                string arrayDimensions = field.GetStructureFieldArrayDimensions();
                WriteField(
                    table,
                    body,
                    path,
                    field,
                    DataTypeGenerator.GetDefinitionDataType(m_context.ModelDesign, field),
                    isVariant
                        ? ValueRanks.Scalar
                        : field.ValueRank.GetValueRankValue(arrayDimensions),
                    isVariant ? null : field.ValueRank.GetArrayDimensionsValue(arrayDimensions),
                    DataTypeGenerator.IsOptionalInDefinition(field, structureType));
            }
            return true;
        }

        private bool WriteChildren(
            NodeStateTableWriter table,
            RecordWriter body,
            NodeToGenerate node,
            bool declarationOnly)
        {
            var children = new List<(NodeToGenerate Node, ChildCreation Creation)>();
            foreach (NodeToGenerate child in node.AllChildren)
            {
                if (GetChildCreation(child, declarationOnly) is ChildCreation creation)
                {
                    children.Add((child, creation));
                }
            }
            if (children.Count == 0)
            {
                return false;
            }
            body.Write(children.Count);
            foreach ((NodeToGenerate child, ChildCreation creation) in children)
            {
                TableRecord record = GetRecord(creation.Design.SymbolicId.Name);
                List<(NodeToGenerate Singleton, NodeToGenerate, string SymbolicId)> alternatives =
                    creation.UsesSlot ? FindSingletonChildren(child) : [];
                string? slot = null;
                string? setter = null;
                if (creation.UsesSlot)
                {
                    var parent = (InstanceDesign)node.Design!;
                    slot = GetSlotName(parent, creation.Design, out bool isHidden);
                    if (isHidden)
                    {
                        slot = null;
                        setter = CoreUtils.Format(
                            "(({0})parent).CreateOrReplace{1}(context, child, assignInstanceNodeIds: false);",
                            GetStateClassName(parent),
                            creation.Design.SymbolicName.Name);
                    }
                    else if (slot == GetBrowseName(record.Node.Design!) &&
                        alternatives.TrueForAll(
                            a => slot == GetBrowseName(GetRecord(a.SymbolicId).Node.Design!)))
                    {
                        slot = null;
                    }
                }
                body.Write((int)(
                    (creation.UsesSlot ? ChildFlags.Slot : 0) |
                    (creation.ForInstance ? ChildFlags.ForInstance : 0) |
                    (creation.InstanceOnly ? ChildFlags.InstanceOnly : 0) |
                    (alternatives.Count > 0 ? ChildFlags.WellKnownInstances : 0) |
                    (slot != null ? ChildFlags.SlotName : 0) |
                    (setter != null ? ChildFlags.Setter : 0)));
                body.Write(record.Index);
                if (slot != null)
                {
                    body.Write(table.GetStringIndex(slot));
                }
                if (setter != null)
                {
                    body.Write(table.GetChildSetterIndex(setter));
                }
                if (alternatives.Count > 0)
                {
                    body.Write(alternatives.Count);
                    foreach ((NodeToGenerate singleton, NodeToGenerate _, string symbolicId) in alternatives)
                    {
                        WriteNodeId(table, body, singleton.Design);
                        body.Write(GetRecord(symbolicId).Index);
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// Gets the browse name by which the state class of the parent finds
        /// the slot of a child: the one that the type which declares the property
        /// gives it. An override with the same class has no property of its own.
        /// </summary>
        /// <param name="parent">The parent.</param>
        /// <param name="child">The child.</param>
        /// <param name="isHidden">
        /// Whether the class finds another child by that name. It compares the
        /// text only, and looks at the children of a subtype first.
        /// </param>
        private string GetSlotName(InstanceDesign parent, InstanceDesign child, out bool isHidden)
        {
            var declarations = new List<InstanceDesign>();
            for (TypeDesign? type = parent.TypeDefinitionNode; type != null; type = type.BaseTypeNode)
            {
                declarations.AddRange((type.Children?.Items ?? []).Where(
                    item => item.ModellingRule is ModellingRule.Mandatory or ModellingRule.Optional));
            }
            InstanceDesign? declaration = declarations.Find(
                item => item.SymbolicName.Name == child.SymbolicName.Name && HasProperty(item));
            string slot = declaration != null ? GetBrowseName(declaration) : child.SymbolicName.Name;
            isHidden = declaration != declarations.Find(
                item => GetBrowseName(item) == slot && HasProperty(item));
            return slot;

            bool HasProperty(InstanceDesign item)
            {
                return !item.IsOverriddenWithSameClass(
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces);
            }
        }

        private static string GetBrowseName(NodeDesign design)
        {
            return string.IsNullOrEmpty(design.BrowseName)
                ? design.SymbolicName.Name
                : design.BrowseName;
        }

        /// <summary>
        /// Writes a value from the expression that creates it. The expression
        /// is kept if the table has no representation for the value, so every
        /// value works.
        /// </summary>
        private void WriteValue(
            NodeStateTableWriter table,
            RecordWriter body,
            NodeDesign node,
            Func<Func<System.Xml.XmlElement, string?>, string> getValueAsCode)
        {
            RecordWriter? complexValue = null;
            string code = getValueAsCode(element =>
            {
                complexValue = TryWriteComplexValue(table, node, element);
                return complexValue != null ? kComplexValue : null;
            });
            if (code == kComplexValue)
            {
                body.Write(complexValue!);
                return;
            }
            if (code == kNullValue)
            {
                body.Write((int)ValueKind.Null);
                return;
            }

            if (!TryWriteLiteral(body, code))
            {
                body.Write((int)ValueKind.Generated);
                body.Write(table.GetValueIndex(code));
            }
        }

        /// <summary>
        /// Writes a Boolean or an integer, such as
        /// <c>global::Opc.Ua.Variant.From((int)5)</c>.
        /// </summary>
        /// <returns><c>false</c> if the code creates another value.</returns>
        private static bool TryWriteLiteral(RecordWriter body, string code)
        {
            if (!code.StartsWith(kLiteralPrefix, StringComparison.Ordinal))
            {
                return false;
            }
            string literal = code[kLiteralPrefix.Length..^1];
            int number = literal.AsSpan().IndexOf(')') + 1;
            return literal[..number] switch
            {
                "" when literal == "false" => Write(ValueKind.False),
                "" when literal == "true" => Write(ValueKind.True),
                "(sbyte)" => WriteSigned(ValueKind.SByte),
                "(byte)" => WriteUnsigned(ValueKind.Byte),
                "(short)" => WriteSigned(ValueKind.Int16),
                "(ushort)" => WriteUnsigned(ValueKind.UInt16),
                "(int)" => WriteSigned(ValueKind.Int32),
                "(uint)" => WriteUnsigned(ValueKind.UInt32),
                "(long)" => WriteSigned(ValueKind.Int64),
                "(ulong)" => WriteUnsigned(ValueKind.UInt64),
                _ => false
            };

            bool Write(ValueKind kind)
            {
                body.Write((int)kind);
                return true;
            }

            bool WriteSigned(ValueKind kind)
            {
                if (!long.TryParse(
                    literal[number..],
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out long value))
                {
                    return false;
                }
                body.Write((int)kind);
                body.WriteSigned(value);
                return true;
            }

            bool WriteUnsigned(ValueKind kind)
            {
                if (!ulong.TryParse(
                    literal[number..],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out ulong value))
                {
                    return false;
                }
                body.Write((int)kind);
                body.Write(value);
                return true;
            }
        }

        /// <summary>
        /// Writes the values of EnumStrings and EnumValues properties, which
        /// are XML in the model.
        /// </summary>
        /// <returns>Null for other values, which stay XML.</returns>
        private RecordWriter? TryWriteComplexValue(
            NodeStateTableWriter table,
            NodeDesign node,
            System.Xml.XmlElement? element)
        {
            if (element == null)
            {
                return null;
            }
            Variant value;
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(element.OuterXml));
                value = Variant.FromXml(stream, EnumValueContext);
            }
            catch (Exception e) when (e is ServiceResultException or XmlException or FormatException)
            {
                return null;
            }

            var body = new RecordWriter();
            if (value.TryGetValue(out ArrayOf<LocalizedText> texts) && !texts.IsNull)
            {
                body.Write((int)ValueKind.LocalizedTexts);
                WriteValueNamespaces(table, body, node);
                body.Write(texts.Count);
                foreach (LocalizedText text in texts)
                {
                    WritePlainText(table, body, text);
                }
                return body;
            }
            if (value.TryGetValue(out ArrayOf<ExtensionObject> extensions) &&
                !extensions.IsNull &&
                extensions.Count > 0)
            {
                body.Write((int)ValueKind.EnumValues);
                WriteValueNamespaces(table, body, node);
                body.Write(extensions.Count);
                foreach (ExtensionObject extension in extensions)
                {
                    if (!extension.TryGetValue(out EnumValueType? enumValue) ||
                        enumValue == null ||
                        !extension.TypeId.Equals(enumValue.XmlEncodingId))
                    {
                        return null;
                    }
                    body.WriteSigned(enumValue.Value);
                    WritePlainText(table, body, enumValue.DisplayName);
                    WritePlainText(table, body, enumValue.Description);
                }
                return body;
            }
            return null;
        }

        /// <summary>
        /// Writes the namespaces that decoding the XML of a value adds to the
        /// namespace table. Nodes that are created later can need them.
        /// </summary>
        private void WriteValueNamespaces(
            NodeStateTableWriter table,
            RecordWriter body,
            NodeDesign node)
        {
            string[] namespaces =
                [.. GetValueNamespaces(node).ToArray().Where(uri => uri != Namespaces.OpcUa)];
            body.Write(namespaces.Length);
            foreach (string namespaceUri in namespaces)
            {
                body.Write(GetNamespaceStringIndex(table, namespaceUri));
            }
        }

        private static void WritePlainText(
            NodeStateTableWriter table,
            RecordWriter body,
            LocalizedText text)
        {
            if (text.Locale == null && text.Text == null)
            {
                body.Write(0);
                return;
            }
            body.Write(1 | (text.Locale != null ? 2 : 0) | (text.Text != null ? 4 : 0));
            if (text.Locale != null)
            {
                body.Write(table.GetStringIndex(text.Locale));
            }
            if (text.Text != null)
            {
                body.Write(table.GetStringIndex(text.Text));
            }
        }

        private static void WriteText(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            TextDesign text)
        {
            WriteText(table, body, path, text.Key, text.Value.Trim());
        }

        private static void WriteText(
            NodeStateTableWriter table,
            RecordWriter body,
            string path,
            string? key,
            string text)
        {
            key ??= string.Empty;
            bool fromPath = key.StartsWith(path, StringComparison.Ordinal);
            body.Write((int)(fromPath ? TextKind.KeyFromPath : TextKind.Key));
            body.Write(table.GetStringIndex(text));
            body.Write(table.GetStringIndex(fromPath ? key[path.Length..] : key));
        }

        private NodeDesign? FindNode(XmlQualifiedName? symbolicId, string type)
        {
            return symbolicId == null
                ? null
                : m_context.ModelDesign.FindNode(symbolicId, symbolicId.Name, type);
        }

        private static void WriteNodeId(
            NodeStateTableWriter table,
            RecordWriter body,
            NodeDesign? node)
        {
            object? identifier = node.GetNodeIdentifier();
            if (identifier == null)
            {
                body.Write(0);
                return;
            }
            WriteNodeId(table, body, identifier, node!.SymbolicId.Namespace);
        }

        private static void WriteNodeId(
            NodeStateTableWriter table,
            RecordWriter body,
            object identifier,
            string namespaceUri)
        {
            int namespaceIndex = GetNamespaceStringIndex(table, namespaceUri);
            if (namespaceIndex == 0 && identifier is uint standardId)
            {
                body.Write((ulong)standardId << 1);
                return;
            }
            IdType idType = identifier switch
            {
                uint => IdType.Numeric,
                string => IdType.String,
                Guid => IdType.Guid,
                _ => IdType.Opaque
            };
            body.Write(((ulong)namespaceIndex << 3) | ((ulong)idType << 1) | 1);
            switch (identifier)
            {
                case uint numeric:
                    body.Write((ulong)numeric);
                    break;
                case string text:
                    body.Write(table.GetStringIndex(text));
                    break;
                case Guid guid:
                    body.Write(table.GetStringIndex(guid.ToString("D", CultureInfo.InvariantCulture)));
                    break;
                case ByteString opaque:
                    body.Write(table.GetStringIndex(opaque.ToBase64()));
                    break;
            }
        }

        private static object GetIdentifier(NodeId nodeId)
        {
            if (nodeId.TryGetValue(out uint numeric))
            {
                return numeric;
            }
            if (nodeId.TryGetValue(out string text))
            {
                return text;
            }
            if (nodeId.TryGetValue(out Guid guid))
            {
                return guid;
            }
            return nodeId.TryGetValue(out ByteString opaque)
                ? opaque
                : throw new InvalidDataException(CoreUtils.Format(
                    "The identifier {0} has an unknown type.",
                    nodeId));
        }

        /// <summary>
        /// Gets the string index of a namespace, which is 0 for the standard one.
        /// </summary>
        private static int GetNamespaceStringIndex(NodeStateTableWriter table, string namespaceUri)
        {
            return namespaceUri == Namespaces.OpcUa ? 0 : table.GetStringIndex(namespaceUri);
        }

        /// <summary>
        /// A context that knows the type of the entries of EnumValues.
        /// </summary>
        private IServiceMessageContext EnumValueContext
        {
            get
            {
                if (m_enumValueContext == null)
                {
                    var factory = new EncodeableFactory();
                    factory.Builder.AddEncodeableType(typeof(EnumValueType)).Commit();
                    m_enumValueContext = new ServiceMessageContext(m_context.Telemetry, factory);
                }
                return m_enumValueContext;
            }
        }

        /// <summary>
        /// A record of the table.
        /// </summary>
        /// <param name="Index">The index of the record.</param>
        /// <param name="Node">The node the record describes.</param>
        /// <param name="IsTypeInstance">
        /// The record creates an instance of a type.
        /// </param>
        /// <param name="IsPlaceholder">The node is a placeholder.</param>
        /// <param name="Name">
        /// The name of the factory without the <c>Create</c> prefix.
        /// </param>
        private sealed record TableRecord(
            int Index,
            NodeToGenerate Node,
            bool IsTypeInstance,
            bool IsPlaceholder,
            string Name);

        private const int kSwitchSize = 32;
        private const string kLiteralPrefix = "global::Opc.Ua.Variant.From(";
        private const string kDisplayNameSuffix = "_DisplayName";
        private const string kComplexValue = "<complex value>";

        // The factory of a child and the factory of an instance of a type can
        // have the same name, because their parameters differ.
        private readonly Dictionary<(string Name, bool IsTypeInstance), TableRecord> m_tableRecords = [];
        private readonly HashSet<string> m_calledFactories = new(StringComparer.Ordinal);
        private IServiceMessageContext? m_enumValueContext;
    }
}
