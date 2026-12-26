// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The simple tier: a few folders, variables and methods under the Objects folder,
    /// described with a builder and served by an <see cref="InMemoryNodeManager"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// NodeIds are strings in the provider's namespace, built from the browse path
    /// (<c>Machine.Temperature</c>). Values come from the variable's
    /// <see cref="VariableValueSource"/> (stored by default, so writes are kept and pushed
    /// to subscribers); methods are bound to a <see cref="MethodCallHandler"/>.
    /// </para>
    /// <code>
    /// server.AddNodeManager(SimpleNodeProvider.Create("urn:example:simple", nodes => nodes
    ///     .Folder("Machine", machine => machine
    ///         .Variable("Temperature", new Variant(21.5))
    ///         .Variable("Setpoint", new Variant(20.0), writable: true)
    ///         .Method("Reset", (context, call) => ResetAsync(call)))));
    /// </code>
    /// </remarks>
    public static class SimpleNodeProvider
    {
        /// <summary>
        /// A node manager factory for the nodes <paramref name="build"/> describes.
        /// </summary>
        /// <param name="namespaceUri">The namespace of the nodes.</param>
        /// <param name="build">Describes the nodes.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public static IAsyncNodeManagerFactory Create(string namespaceUri, Action<SimpleNodeBuilder> build)
        {
            if (namespaceUri == null)
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }
            if (build == null)
            {
                throw new ArgumentNullException(nameof(build));
            }
            var root = new SimpleNodeBuilder(null);
            build(root);
            SimpleNodeBuilder.Entry[] entries = root.Freeze();
            return InMemoryNodeManager.CreateFactory(
                definition => definition.AddNodes(context => Materialize(context, namespaceUri, entries)),
                namespaceUri);
        }

        private static NodeStateCollection Materialize(
            ISystemContext context,
            string namespaceUri,
            SimpleNodeBuilder.Entry[] entries)
        {
            ushort namespaceIndex = (ushort)context.NamespaceUris.GetIndexOrAppend(namespaceUri);
            var nodes = new NodeStateCollection();
            foreach (SimpleNodeBuilder.Entry entry in entries)
            {
                NodeState node = Create(context, null, string.Empty, namespaceIndex, entry);
                // the Objects folder is a node of the server node manager: the inverse
                // reference is published to it through the external-reference protocol.
                node.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                nodes.Add(node);
            }
            return nodes;
        }

        private static NodeState Create(
            ISystemContext context,
            NodeState? parent,
            string parentPath,
            ushort namespaceIndex,
            SimpleNodeBuilder.Entry entry)
        {
            string path = parentPath.Length == 0 ? entry.Name : parentPath + "." + entry.Name;
            var nodeId = new NodeId(path, namespaceIndex);
            var browseName = new QualifiedName(entry.Name, namespaceIndex);
            var displayName = new LocalizedText(entry.Name);
            return entry.Kind switch
            {
                SimpleNodeBuilder.EntryKind.Folder =>
                    CreateFolder(context, parent, path, namespaceIndex, entry, nodeId, browseName, displayName),
                SimpleNodeBuilder.EntryKind.Variable =>
                    CreateVariable(parent, entry, nodeId, browseName, displayName),
                _ => CreateMethod(context, parent, path, namespaceIndex, entry, nodeId, browseName, displayName)
            };
        }

        private static FolderState CreateFolder(
            ISystemContext context,
            NodeState? parent,
            string path,
            ushort namespaceIndex,
            SimpleNodeBuilder.Entry entry,
            NodeId nodeId,
            QualifiedName browseName,
            LocalizedText displayName)
        {
            var folder = new FolderState(parent)
            {
                NodeId = nodeId,
                BrowseName = browseName,
                DisplayName = displayName,
                TypeDefinitionId = ObjectTypeIds.FolderType,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                EventNotifier = EventNotifiers.None
            };
            foreach (SimpleNodeBuilder.Entry child in entry.Children)
            {
                folder.AddChild((BaseInstanceState)Create(context, folder, path, namespaceIndex, child));
            }
            return folder;
        }

        private static BaseDataVariableState CreateVariable(
            NodeState? parent,
            SimpleNodeBuilder.Entry entry,
            NodeId nodeId,
            QualifiedName browseName,
            LocalizedText displayName)
        {
            byte accessLevel = entry.Writable ? AccessLevels.CurrentReadOrWrite : AccessLevels.CurrentRead;
            var variable = new BaseDataVariableState(parent)
            {
                NodeId = nodeId,
                BrowseName = browseName,
                DisplayName = displayName,
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                ReferenceTypeId = parent is FolderState ? ReferenceTypeIds.Organizes : ReferenceTypeIds.HasComponent,
                DataType = entry.DataType,
                ValueRank = entry.ValueRank,
                Value = entry.InitialValue,
                StatusCode = StatusCodes.Good,
                Timestamp = DateTime.UtcNow,
                AccessLevel = accessLevel,
                UserAccessLevel = accessLevel
            };
            if (entry.ValueSource != null)
            {
                variable.ValueSource = entry.ValueSource;
            }
            return variable;
        }

        private static MethodState CreateMethod(
            ISystemContext context,
            NodeState? parent,
            string path,
            ushort namespaceIndex,
            SimpleNodeBuilder.Entry entry,
            NodeId nodeId,
            QualifiedName browseName,
            LocalizedText displayName)
        {
            var method = new MethodState(parent)
            {
                NodeId = nodeId,
                BrowseName = browseName,
                DisplayName = displayName,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                Executable = true,
                UserExecutable = true
            };
            if (entry.InputArguments.Length > 0)
            {
                method.InputArguments = CreateArguments(
                    method, path, namespaceIndex, BrowseNames.InputArguments, entry.InputArguments);
            }
            if (entry.OutputArguments.Length > 0)
            {
                method.OutputArguments = CreateArguments(
                    method, path, namespaceIndex, BrowseNames.OutputArguments, entry.OutputArguments);
            }
            method.OnCall = entry.Handler;
            return method;
        }

        private static PropertyState<ArrayOf<Argument>> CreateArguments(
            MethodState method,
            string methodPath,
            ushort namespaceIndex,
            string browseName,
            Argument[] arguments)
        {
            PropertyState<ArrayOf<Argument>> property = PropertyState<ArrayOf<Argument>>
                .With<StructureBuilder<Argument>>(method);
            property.NodeId = new NodeId(methodPath + "." + browseName, namespaceIndex);
            property.BrowseName = QualifiedName.From(browseName);
            property.DisplayName = LocalizedText.From(browseName);
            property.TypeDefinitionId = VariableTypeIds.PropertyType;
            property.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            property.DataType = DataTypeIds.Argument;
            property.ValueRank = ValueRanks.OneDimension;
            property.Value = arguments;
            property.AccessLevel = AccessLevels.CurrentRead;
            property.UserAccessLevel = AccessLevels.CurrentRead;
            return property;
        }
    }

    /// <summary>
    /// Describes the nodes of a <see cref="SimpleNodeProvider"/>.
    /// </summary>
    public sealed class SimpleNodeBuilder
    {
        internal SimpleNodeBuilder(Entry? owner)
        {
            m_owner = owner;
        }

        /// <summary>
        /// Adds a folder and describes its children.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public SimpleNodeBuilder Folder(string name, Action<SimpleNodeBuilder>? children = null)
        {
            Entry entry = Add(name, EntryKind.Folder);
            if (children != null)
            {
                var builder = new SimpleNodeBuilder(entry);
                children(builder);
                entry.Children = builder.Freeze();
            }
            return this;
        }

        /// <summary>
        /// Adds a variable that keeps its value (writes are stored and pushed to subscribers).
        /// </summary>
        /// <param name="name">The browse name.</param>
        /// <param name="initialValue">The initial value; its type is the data type of the variable.</param>
        /// <param name="writable">Whether clients may write the value.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is <c>null</c>.</exception>
        public SimpleNodeBuilder Variable(string name, Variant initialValue, bool writable = false)
        {
            Entry entry = Add(name, EntryKind.Variable);
            entry.InitialValue = initialValue;
            entry.DataType = TypeInfo.GetDataTypeId(initialValue);
            entry.ValueRank = initialValue.TypeInfo.ValueRank;
            entry.Writable = writable;
            return this;
        }

        /// <summary>
        /// Adds a variable whose value a source provides (a callback or external I/O).
        /// </summary>
        /// <param name="name">The browse name.</param>
        /// <param name="dataType">The data type.</param>
        /// <param name="source">The value source.</param>
        /// <param name="writable">Whether clients may write the value.</param>
        /// <param name="valueRank">The value rank.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public SimpleNodeBuilder Variable(
            string name,
            NodeId dataType,
            VariableValueSource source,
            bool writable = false,
            int valueRank = ValueRanks.Scalar)
        {
            Entry entry = Add(name, EntryKind.Variable);
            entry.DataType = dataType;
            entry.ValueRank = valueRank;
            entry.ValueSource = source ?? throw new ArgumentNullException(nameof(source));
            entry.Writable = writable;
            return this;
        }

        /// <summary>
        /// Adds a method.
        /// </summary>
        /// <param name="name">The browse name.</param>
        /// <param name="handler">Executes the call.</param>
        /// <param name="inputArguments">The input arguments.</param>
        /// <param name="outputArguments">The output arguments.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public SimpleNodeBuilder Method(
            string name,
            MethodCallHandler handler,
            Argument[]? inputArguments = null,
            Argument[]? outputArguments = null)
        {
            Entry entry = Add(name, EntryKind.Method);
            entry.Handler = handler ?? throw new ArgumentNullException(nameof(handler));
            entry.InputArguments = inputArguments ?? [];
            entry.OutputArguments = outputArguments ?? [];
            return this;
        }

        internal Entry[] Freeze()
        {
            return [.. m_entries];
        }

        private Entry Add(string name, EntryKind kind)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentNullException(nameof(name));
            }
            if (kind == EntryKind.Method && m_owner == null)
            {
                throw new ArgumentException("A method needs a folder as its object.", nameof(name));
            }
            foreach (Entry existing in m_entries)
            {
                if (existing.Name == name)
                {
                    throw new ArgumentException($"The name '{name}' is already used.", nameof(name));
                }
            }
            var entry = new Entry(name, kind);
            m_entries.Add(entry);
            return entry;
        }

        internal enum EntryKind
        {
            Folder,
            Variable,
            Method
        }

        internal sealed class Entry(string name, EntryKind kind)
        {
            public string Name { get; } = name;
            public EntryKind Kind { get; } = kind;
            public Entry[] Children { get; set; } = [];
            public Variant InitialValue { get; set; }
            public NodeId DataType { get; set; } = DataTypeIds.BaseDataType;
            public int ValueRank { get; set; } = ValueRanks.Scalar;
            public VariableValueSource? ValueSource { get; set; }
            public bool Writable { get; set; }
            public MethodCallHandler? Handler { get; set; }
            public Argument[] InputArguments { get; set; } = [];
            public Argument[] OutputArguments { get; set; } = [];
        }

        private readonly Entry? m_owner;
        private readonly List<Entry> m_entries = [];
    }
}
