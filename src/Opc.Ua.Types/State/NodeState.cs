// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// The base class for custom nodes.
    /// </summary>
    public abstract partial class NodeState : IFormattable, ICloneable
    {
        /// <summary>
        /// Creates an empty object.
        /// </summary>
        /// <param name="nodeClass">The node class.</param>
        protected NodeState(NodeClass nodeClass)
        {
            NodeClass = nodeClass;
        }

        /// <inheritdoc/>
        public object Clone()
        {
            NodeState copy = CreateCopy();
            CopyTo(copy);
            return copy;
        }

        /// <inheritdoc/>
        /// <param name="node">The node state.</param>
        public virtual bool DeepEquals(NodeState node)
        {
            // Compare references and children
            if (ReferenceEquals(this, node))
            {
                return true;
            }

            if (node is not null &&
                EqualityComparer<object>.Default.Equals(Handle, node.Handle) &&
                ChangeMasks == node.ChangeMasks &&
                SymbolicName == node.SymbolicName &&
                NodeId == node.NodeId &&
                NodeClass == node.NodeClass &&
                BrowseName == node.BrowseName &&
                DisplayName == node.DisplayName &&
                Description == node.Description &&
                WriteMask == node.WriteMask &&
                UserWriteMask == node.UserWriteMask &&
                RolePermissions == node.RolePermissions &&
                UserRolePermissions == node.UserRolePermissions &&
                AccessRestrictions == node.AccessRestrictions &&
                AreEventsMonitored == node.AreEventsMonitored &&
                Initialized == node.Initialized &&
                ValidationRequired == node.ValidationRequired &&

                // TODO: Remove below as not needed during runtime
                EqualityComparer<XmlElement[]>.Default.Equals(
                    Extensions, node.Extensions) &&
                EqualityComparer<IList<string>>.Default.Equals(
                    Categories, node.Categories) &&
                ReleaseStatus == node.ReleaseStatus &&
                Specification == node.Specification &&
                NodeSetDocumentation == node.NodeSetDocumentation &&
                DesignToolOnly == node.DesignToolOnly)
            {
                if (!ArrayEqualityComparer<IReference>.Default.Equals(
                    GetReferenceKeys(), node.GetReferenceKeys()))
                {
                    return false;
                }

                BaseInstanceState[]? children = null;
                if (Volatile.Read(ref m_childrenLock) is { } childrenLock)
                {
                    lock (childrenLock)
                    {
                        children = m_children?.ToArray();
                    }
                }
                if (!ArrayEqualityComparer<BaseInstanceState>.Default.Equals(
                    children, node.m_children?.ToArray()))
                {
                    return false;
                }
                return true;
            }
            return false;
        }

        /// <inheritdoc/>
        public virtual int DeepGetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ChangeMasks);
            hash.Add(SymbolicName);
            hash.Add(NodeId);
            hash.Add(NodeClass);
            hash.Add(BrowseName);
            hash.Add(DisplayName);
            hash.Add(Description);
            hash.Add(WriteMask);
            hash.Add(UserWriteMask);
            hash.Add(RolePermissions);
            hash.Add(UserRolePermissions);
            hash.Add(AccessRestrictions);
            hash.Add(Extensions);
            hash.Add(Categories);
            hash.Add(ReleaseStatus);
            hash.Add(Specification);
            hash.Add(NodeSetDocumentation);
            hash.Add(DesignToolOnly);
            return hash.ToHashCode();
        }

        /// <summary>
        /// Create a copy of the node state which will become
        /// the target node state for the CopyTo operation
        /// </summary>
        /// <returns></returns>
        protected abstract NodeState CreateCopy();

        /// <summary>
        /// Whether a requested optional child still needs its declaration defaults.
        /// </summary>
        /// <param name="child">The requested optional child.</param>
        protected static bool NeedsOptionalInitialization(BaseInstanceState child)
        {
            return !child.m_initializedFromSource && !child.IsCreated;
        }

        /// <summary>
        /// Clones a child and assigns the copy to its new parent.
        /// </summary>
        /// <typeparam name="TChild">The child state type.</typeparam>
        /// <param name="child">The child to copy, if present.</param>
        /// <param name="parent">The parent of the copied child.</param>
        protected static TChild? CloneChild<TChild>(TChild? child, NodeState parent)
            where TChild : BaseInstanceState
        {
            if (child == null)
            {
                return null;
            }
            var copy = (TChild)child.Clone();
            copy.Parent = parent;
            return copy;
        }

        /// <summary>
        /// Copy all state to the target node state. This performs
        /// the actual deep copy of the node state.
        /// </summary>
        /// <param name="target"></param>
        protected virtual void CopyTo(NodeState target)
        {
            target.Handle = Handle;
            target.SymbolicName = SymbolicName;
            target.NodeClass = NodeClass;
            target.m_nodeId = m_nodeId;
            target.SetBrowseNameAndInvalidateParentIndex(m_browseName);
            target.m_displayName = m_displayName;
            target.m_description = m_description;
            target.m_writeMask = m_writeMask;
            target.m_userWriteMask = m_userWriteMask;

            // the copy is new: storing the permissions does not change those of any node.
            target.InitializeRolePermissions(RolePermissions, UserRolePermissions);
            target.AccessRestrictions = AccessRestrictions;

            if (GetReferenceKeys() is { } references)
            {
                target.AddReferences(references);
            }

            List<BaseInstanceState>? children = CopyChildrenList();
            if (children != null)
            {
                target.GetOrCreateChildrenLock();
                target.m_children = new List<BaseInstanceState>(children.Count);
                for (int ii = 0; ii < children.Count; ii++)
                {
                    BaseInstanceState child = CloneChild(children[ii], target)!;
                    target.m_children.Add(child);
                }
            }

            // TODO: Remove below as not needed during runtime
            target.Categories = Categories;
            target.Specification = Specification;
            target.DesignToolOnly = DesignToolOnly;
            target.ReleaseStatus = ReleaseStatus;
            target.NodeSetDocumentation = NodeSetDocumentation;
            target.Extensions = Extensions;

            // Assigned last so that the copy reports the same change mask as
            // the source instead of the bits the property setters and
            // AddReferences above raise.
            target.m_changeMasks = m_changeMasks;
            target.m_initializedFromSource = m_initializedFromSource;
        }

        /// <summary>
        /// Makes a copy of all children.
        /// Children must implement MemberwiseClone or ICloneable.
        /// </summary>
        protected object CloneChildren(NodeState clone)
        {
            List<BaseInstanceState>? children = CopyChildrenList();

            if (children != null)
            {
                clone.GetOrCreateChildrenLock();
                clone.m_children = new List<BaseInstanceState>(children.Count);

                for (int ii = 0; ii < children.Count; ii++)
                {
                    BaseInstanceState child = CoreUtils.Clone(children[ii])!;
                    clone.m_children.Add(child);
                }
            }

            clone.m_changeMasks = NodeStateChangeMasks.None;

            return clone;
        }

        /// <summary>
        /// Allows a subclass to consume the telemetry context to create loggers or any other observability
        /// instruments. This method is called by all Initialize overloads. However, it is possible that it
        /// is not called if any of them does not call their base implementation.  Therefore it is advised
        /// to always initialize a logger using the Utils.NullLogger.Instance to avoid Null reference exceptions.
        /// </summary>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        protected virtual void Initialize(ITelemetryContext telemetry)
        {
            // defined by subclass.
        }

        /// <summary>
        /// When overridden in a derived class, initializes the instance with the default values.
        /// </summary>
        /// <param name="context">The object that describes how access the system containing the data.</param>
        protected virtual void Initialize(ISystemContext context)
        {
            Initialize(context.Telemetry);
            m_initializedFromSource = false;

            // defined by subclass.
        }

        /// <summary>
        /// When overridden in a derived class, initializes the any option children defined for the instance.
        /// </summary>
        /// <param name="context">The object that describes how access the system containing the data.</param>
        protected virtual void InitializeOptionalChildren(ISystemContext context)
        {
            // defined by subclass.
        }

        /// <summary>
        /// Initializes the instance with the XML or binary (array of bytes) representation contained in the string.
        /// </summary>
        /// <param name="context">The object that describes how access the system containing the data.</param>
        /// <param name="initializationString">The initialization string that is used to initializes the node.</param>
        public virtual void Initialize(ISystemContext context, string initializationString)
        {
            if (initializationString.StartsWith('<', StringComparison.Ordinal))
            {
                using var reader = new StringReader(initializationString);
                LoadFromXml(context, reader);
            }
            else
            {
                byte[] bytes = Convert.FromBase64String(initializationString);

                using var istrm = new MemoryStream(bytes);
                LoadAsBinary(context, istrm);
            }
        }

        /// <summary>
        /// Initializes the instance with the XML or binary (array of bytes) representation contained in the string.
        /// </summary>
        /// <param name="context">The object that describes how access the system containing the data.</param>
        /// <param name="initializationString">The initialization string that is used to initializes the node.</param>
        /// <param name="encoding">The initialization string is a utf8 xml string or binary</param>
        /// <exception cref="NotSupportedException"></exception>
        public virtual void Initialize(ISystemContext context, ReadOnlySpan<byte> initializationString, EncodingType encoding)
        {
            using var istrm = new MemoryStream(initializationString.ToArray());
            switch (encoding)
            {
                case EncodingType.Xml:
                    LoadFromXml(context, istrm);
                    break;
                case EncodingType.Binary:
                    LoadAsBinary(context, istrm);
                    break;
                default:
                    throw new NotSupportedException("Json encoding is not yet supported");
            }
        }

        /// <summary>
        /// Initializes the instance with attributes children and references from the source node state.
        /// This is called when deserializing a raw nodestate and initializing a generated class with its
        /// values, including properties etc. Generated classes override this to also perform initialization
        /// of any optional children added to the node state BEFORE calling this method.
        /// </summary>
        /// <param name="context">The object that describes how access the system containing the data.</param>
        /// <param name="source">The source node.</param>
        protected virtual void Initialize(ISystemContext context, NodeState source)
        {
            Initialize(context.Telemetry);
            m_initializedFromSource = false;

            Handle = source.Handle;
            SymbolicName = source.SymbolicName;
            m_nodeId = source.m_nodeId;
            NodeClass = source.NodeClass;
            SetBrowseNameAndInvalidateParentIndex(source.m_browseName);
            m_displayName = source.m_displayName;
            m_description = source.m_description;
            m_writeMask = source.m_writeMask;
            m_children = null;
            ResetReferences();
            m_changeMasks = NodeStateChangeMasks.None;

            // Note: unlike CopyTo, this deliberately does not carry over
            // m_userWriteMask, RolePermissions, UserRolePermissions or
            // AccessRestrictions. Initialize instantiates a node from a
            // prototype rather than cloning it, and propagating the prototype's
            // access control makes the instance inherit restrictions it never
            // had - the GDS certificate group nodes become unreadable for the
            // users that could read them before. Whether an instance should
            // inherit its prototype's permissions is a security decision for
            // the address space to make, not a copy detail.

            var children = new List<BaseInstanceState>();
            source.GetChildren(context, children);

            // Every child created below is initialized from its source right
            // afterwards, which overwrites the NodeId a factory would hand out
            // here, so the copy must not consume identifiers for them.
            for (int ii = 0; ii < children.Count; ii++)
            {
                BaseInstanceState sourceChild = children[ii];
                BaseInstanceState? child = CreateChild(
                    context,
                    sourceChild.BrowseName,
                    assignInstanceNodeIds: false);

                if (child == null)
                {
                    child = (BaseInstanceState)sourceChild.Clone();
                    AddChild(child);
                }

                child.Initialize(context, sourceChild);
            }

            var references = new List<IReference>();
            source.GetReferences(context, references);

            for (int ii = 0; ii < references.Count; ii++)
            {
                IReference reference = references[ii];
                AddReference(reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
            }
            m_initializedFromSource = true;
        }

        /// <summary>
        /// Returns a string representation of the node.
        /// </summary>
        /// <returns>
        /// A <see cref="string"/> that represents the current <see cref="object"/>.
        /// </returns>
        public override string ToString()
        {
            return ToString(null, null);
        }

        /// <summary>
        /// Returns a string representation of the node.
        /// </summary>
        /// <param name="format">The <see cref="string"/> specifying the format to use.
        /// -or-
        /// null to use the default format defined for the type of the <see cref="IFormattable"/> implementation.</param>
        /// <param name="formatProvider">The <see cref="IFormatProvider"/> to use to format the value.
        /// -or-
        /// null to obtain the numeric format information from the current locale setting of the operating system.</param>
        /// <returns>
        /// A <see cref="string"/> containing the value of the current instance in the specified format.
        /// </returns>
        /// <exception cref="FormatException"></exception>
        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            if (format != null)
            {
                throw new FormatException(CoreUtils.Format("Invalid format string: '{0}'.", format));
            }

            if (!m_browseName.IsNull)
            {
                return string.Format(formatProvider, "[{0}]{1}", NodeClass, m_displayName);
            }

            return string.Format(formatProvider, "[{0}]{1}", NodeClass, m_nodeId);
        }

        /// <summary>
        /// An arbitrary handle associated with the node.
        /// </summary>
        public object? Handle { get; set; }

        /// <summary>
        /// What has changed in the node since <see cref="ClearChangeMasks"/> was last called.
        /// </summary>
        /// <value>The change masks that indicates what has changed in a node.</value>
        public NodeStateChangeMasks ChangeMasks
        {
            get => m_changeMasks;
            protected set
            {
                if ((value & NodeStateChangeMasks.Deleted) != 0)
                {
                    InvalidatePermissionVerdicts();
                }
                m_changeMasks = value;
            }
        }

        /// <summary>
        /// A symbolic name for the node that is not expected to be globally unique.
        /// </summary>
        /// <value>The name of the symbolic.</value>
        /// <remarks>
        /// This string can only contain characters that are valid for an XML element name.
        /// </remarks>
        public string SymbolicName { get; set; } = string.Empty;

        /// <summary>
        /// The identifier for the node.
        /// </summary>
        /// <value>An instance that stores an identifier for a node in a server's address space.</value>
        public NodeId NodeId
        {
            get => m_nodeId;
            set
            {
                if (m_nodeId != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_nodeId = value;
            }
        }

        /// <summary>
        /// The class for the node.
        /// </summary>
        /// <value>The node class that is a description of the node.</value>
        public NodeClass NodeClass { get; private set; }

        /// <summary>
        /// The browse name of the node.
        /// </summary>
        /// <value>The name qualified with a namespace.</value>
        public QualifiedName BrowseName
        {
            get => m_browseName;
            set
            {
                if (m_browseName != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue;
                }

                SetBrowseNameAndInvalidateParentIndex(value);
            }
        }

        /// <summary>
        /// The display name for the node.
        /// </summary>
        /// <value>Human readable qualified with a locale.</value>
        public LocalizedText DisplayName
        {
            get => m_displayName;
            set
            {
                if (m_displayName != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_displayName = value;
            }
        }

        /// <summary>
        /// The localized description for the node.
        /// </summary>
        /// <value>Human readable qualified with a locale.</value>
        public LocalizedText Description
        {
            get => m_description;
            set
            {
                if (m_description != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_description = value;
            }
        }

        /// <summary>
        /// Specifies which attributes are writeable.
        /// </summary>
        /// <value>A description for the AttributeWriteMask of the node fields.</value>
        public AttributeWriteMask WriteMask
        {
            get => m_writeMask;
            set
            {
                if (m_writeMask != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_writeMask = value;
            }
        }

        /// <summary>
        /// Specifies which attributes are writeable for the current user.
        /// </summary>
        /// <value>A description for the AttributeWriteMask of the node fields.</value>
        public AttributeWriteMask UserWriteMask
        {
            get => m_userWriteMask;
            set
            {
                if (m_userWriteMask != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_userWriteMask = value;
            }
        }

        /// <summary>
        /// Specifies a list of permissions for the node assigned to roles.
        /// </summary>
        /// <value>The Permissions that apply to the node.</value>
        public ArrayOf<RolePermissionType> RolePermissions
        {
            get
            {
                NodeStateSecurityData? data = Volatile.Read(ref m_securityData);
                if (data is null)
                {
                    return default;
                }
                return data.RolePermissions;
            }
            set
            {
                if (RolePermissions != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue | NodeStateChangeMasks.RolePermissions;
                }

                SetRolePermissions(value);
            }
        }

        /// <summary>
        /// Specifies a list of permissions for the node assigned to roles for the current user.
        /// </summary>
        /// <value>The Permissions that apply to the node for the current user.</value>
        public ArrayOf<RolePermissionType> UserRolePermissions
        {
            get
            {
                NodeStateSecurityData? data = Volatile.Read(ref m_securityData);
                if (data is null)
                {
                    return default;
                }
                return data.UserRolePermissions;
            }
            set
            {
                if (UserRolePermissions != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue | NodeStateChangeMasks.RolePermissions;
                }

                NodeStateSecurityData? data = value.IsNull
                    ? Volatile.Read(ref m_securityData)
                    : GetOrCreateSecurityData();
                if (data != null && data.UserRolePermissions != value)
                {
                    data.UserRolePermissions = value;
                    Interlocked.Increment(ref s_rolePermissionsVersion);
                }
            }
        }

        /// <summary>
        /// Specifies  a mask indicating any access restrictions that apply to the node.
        /// </summary>
        /// <value>The server specific access restrictions of the node.</value>
        public AccessRestrictionType? AccessRestrictions
        {
            get => Volatile.Read(ref m_securityData)?.AccessRestrictions;
            set
            {
                if (AccessRestrictions != value)
                {
                    m_changeMasks |= NodeStateChangeMasks.NonValue;
                }

                SetAccessRestrictions(value);
            }
        }

        /// <summary>
        /// Indicates this node is part of a type hierarchy (ObjectType/VariableType
        /// or a child thereof). Type hierarchy nodes are universally accessible
        /// regardless of AccessRestrictions and RolePermissions.
        /// </summary>
        public bool IsPartOfTypeHierarchy { get; set; }

        /// <summary>
        /// Gets or sets the extensions of the node set. Property used when importing NodeSet2.xml files.
        /// </summary>
        /// <value>
        /// The extensions.
        /// </value>
        public XmlElement[]? Extensions
        {
            get => Volatile.Read(ref m_designMetadata)?.Extensions;
            set
            {
                if (value is not null)
                {
                    GetOrCreateDesignMetadata().Extensions = value;
                }
                else
                {
                    NodeStateDesignMetadata? bag = Volatile.Read(ref m_designMetadata);
                    bag?.Extensions = null;
                }
            }
        }

        /// <summary>
        /// The categories assigned to the node.
        /// </summary>
        public IList<string>? Categories
        {
            get => Volatile.Read(ref m_designMetadata)?.Categories;
            set
            {
                if (value is not null)
                {
                    GetOrCreateDesignMetadata().Categories = value;
                }
                else
                {
                    NodeStateDesignMetadata? bag = Volatile.Read(ref m_designMetadata);
                    bag?.Categories = null;
                }
            }
        }

        /// <summary>
        /// The release status for the node.
        /// </summary>
        public Export.ReleaseStatus ReleaseStatus
        {
            get => Volatile.Read(ref m_designMetadata)?.ReleaseStatus ?? default;
            set
            {
                if (value != default)
                {
                    GetOrCreateDesignMetadata().ReleaseStatus = value;
                }
                else
                {
                    NodeStateDesignMetadata? bag = Volatile.Read(ref m_designMetadata);
                    bag?.ReleaseStatus = default;
                }
            }
        }

        /// <summary>
        /// The specification that defines the node.
        /// </summary>
        public string? Specification
        {
            get => Volatile.Read(ref m_designMetadata)?.Specification;
            set
            {
                if (value is not null)
                {
                    GetOrCreateDesignMetadata().Specification = value;
                }
                else
                {
                    NodeStateDesignMetadata? bag = Volatile.Read(ref m_designMetadata);
                    bag?.Specification = null;
                }
            }
        }

        /// <summary>
        /// The documentation for the node that is saved in the NodeSet.
        /// </summary>
        public string? NodeSetDocumentation
        {
            get => Volatile.Read(ref m_designMetadata)?.NodeSetDocumentation;
            set
            {
                if (value is not null)
                {
                    GetOrCreateDesignMetadata().NodeSetDocumentation = value;
                }
                else
                {
                    NodeStateDesignMetadata? bag = Volatile.Read(ref m_designMetadata);
                    bag?.NodeSetDocumentation = null;
                }
            }
        }

        /// <summary>
        /// Indicates this node is used only by a design tool and should not be published to clients.
        /// </summary>
        public bool DesignToolOnly
        {
            get => Volatile.Read(ref m_designMetadata)?.DesignToolOnly ?? false;
            set
            {
                if (value)
                {
                    GetOrCreateDesignMetadata().DesignToolOnly = true;
                }
                else
                {
                    NodeStateDesignMetadata? bag = Volatile.Read(ref m_designMetadata);
                    bag?.DesignToolOnly = false;
                }
            }
        }

        /// <summary>
        /// Exports a copy of the node to a node table.
        /// </summary>
        /// <param name="context">The object that describes how access the system containing the data.</param>
        /// <param name="table">A table of nodes.</param>
        /// <exception cref="ServiceResultException"></exception>
        public void Export(ISystemContext context, NodeTable table)
        {
            Node node;
            switch (NodeClass)
            {
                case NodeClass.Object:
                    node = new ObjectNode();
                    break;
                case NodeClass.ObjectType:
                    node = new ObjectTypeNode();
                    break;
                case NodeClass.Variable:
                    node = new VariableNode();
                    break;
                case NodeClass.VariableType:
                    node = new VariableTypeNode();
                    break;
                case NodeClass.Method:
                    node = new MethodNode();
                    break;
                case NodeClass.ReferenceType:
                    node = new ReferenceTypeNode();
                    break;
                case NodeClass.DataType:
                    node = new DataTypeNode();
                    break;
                case NodeClass.View:
                    node = new ViewNode();
                    break;
                case NodeClass.Unspecified:
                    node = new Node();
                    break;
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected NodeClass value: {NodeClass}");
            }

            Export(context, node);

            var references = new List<IReference>();
            GetReferences(context, references);

            for (int ii = 0; ii < references.Count; ii++)
            {
                node.ReferenceTable.Add(references[ii]);
            }

            table.Attach(node);

            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                children[ii].Export(context, table);
            }
        }

        /// <summary>
        /// Exports a copy of the node to a node table.
        /// </summary>
        /// <param name="context">The object that describes how access the system containing the data.</param>
        /// <param name="node">The node to update with the values from the instance.</param>
        protected virtual void Export(ISystemContext context, Node node)
        {
            node.NodeId = NodeId;
            node.NodeClass = NodeClass;
            node.BrowseName = BrowseName;
            node.DisplayName = DisplayName;
            node.Description = Description;
            node.WriteMask = (uint)WriteMask;
            node.UserWriteMask = (uint)UserWriteMask;
        }

        /// <summary>
        /// Saves the node as XML in a stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="ostrm">The stream to write.</param>
        public void SaveAsXml(ISystemContext context, Stream ostrm)
        {
            IServiceMessageContext messageContext = context.AsMessageContext();

            XmlWriterSettings settings = CoreUtils.DefaultXmlWriterSettings();
            settings.CloseOutput = true;
            using var writer = XmlWriter.Create(ostrm, settings);
            var root = new XmlQualifiedName(
                SymbolicName,
                context.NamespaceUris.GetString(BrowseName.NamespaceIndex));

            using var encoder = new XmlEncoder(root, writer, messageContext);
            encoder.SaveStringTable("NamespaceUris", "NamespaceUri", context.NamespaceUris);
            encoder.SaveStringTable("ServerUris", "ServerUri", context.ServerUris);

            Save(context, encoder);
            SaveReferences(context, encoder);
            SaveChildren(context, encoder);

            encoder.Close();
        }

        /// <summary>
        /// Saves the node in a binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="ostrm">The stream to write.</param>
        public void SaveAsBinary(ISystemContext context, Stream ostrm)
        {
            IServiceMessageContext messageContext = context.AsMessageContext();

            using var encoder = new BinaryEncoder(ostrm, messageContext, true);
            encoder.SaveStringTable(context.NamespaceUris);
            encoder.SaveStringTable(context.ServerUris);

            AttributesToSave attributesToSave = GetAttributesToSave(context);
            encoder.WriteUInt32(null, (uint)attributesToSave);

            Save(context, encoder, attributesToSave);
            SaveReferences(context, encoder);
            SaveChildren(context, encoder);

            encoder.Close();
        }

        /// <summary>
        /// Saves the object in the binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The stream to write.</param>
        public void SaveAsBinary(ISystemContext context, BinaryEncoder encoder)
        {
            AttributesToSave attributesToSave = GetAttributesToSave(context);
            encoder.WriteUInt32(null, (uint)attributesToSave);

            Save(context, encoder, attributesToSave);
            SaveReferences(context, encoder);
            SaveChildren(context, encoder);
        }

        /// <summary>
        /// Loads the node from a binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="istrm">The stream to read.</param>
        /// <exception cref="ServiceResultException">
        /// The child hierarchy exceeds the binary decoder's nesting limit.
        /// </exception>
        public void LoadAsBinary(ISystemContext context, Stream istrm)
        {
            IServiceMessageContext messageContext = context.AsMessageContext();

            using var decoder = new BinaryDecoder(istrm, messageContext, true);
            // check if a namespace table was provided.
            var namespaceUris = new NamespaceTable();

            if (!decoder.LoadStringTable(namespaceUris))
            {
                namespaceUris = null;
            }

            // check if a server uri table was provided.
            var serverUris = new StringTable();

            if (namespaceUris != null && namespaceUris.Count > 1)
            {
                serverUris.Append(namespaceUris.GetString(1)!);
            }

            if (!decoder.LoadStringTable(serverUris))
            {
                serverUris = null;
            }

            // setup the mappings to use during decoding.
            decoder.SetMappingTables(namespaceUris, serverUris);

            // update the node and children.
            var attributesToLoad = (AttributesToSave)decoder.ReadUInt32(null);
            ApplyBinaryDefaults(this, attributesToLoad);
            Update(context, decoder, attributesToLoad);
            UpdateReferences(context, decoder);
            UpdateChildren(context, decoder);
        }

        /// <summary>
        /// Flags which control the serialization of a NodeState in a stream.
        /// </summary>
        [Flags]
        public enum AttributesToSave : uint
        {
            /// <summary>
            /// The default value.
            /// </summary>
            None = 0x00000000,

            /// <summary>
            /// The AccessLevel attribute.
            /// </summary>
            AccessLevel = 0x00000001,

            /// <summary>
            /// The ArrayDimensions attribute.
            /// </summary>
            ArrayDimensions = 0x00000002,

            /// <summary>
            /// The BrowseName attribute.
            /// </summary>
            BrowseName = 0x00000004,

            /// <summary>
            /// The ContainsNoLoops attribute.
            /// </summary>
            ContainsNoLoops = 0x00000008,

            /// <summary>
            /// The DataType attribute.
            /// </summary>
            DataType = 0x00000010,

            /// <summary>
            /// The Description attribute.
            /// </summary>
            Description = 0x00000020,

            /// <summary>
            /// The DisplayName attribute.
            /// </summary>
            DisplayName = 0x00000040,

            /// <summary>
            /// The EventNotifier attribute.
            /// </summary>
            EventNotifier = 0x00000080,

            /// <summary>
            /// The Executable attribute.
            /// </summary>
            Executable = 0x00000100,

            /// <summary>
            /// The Historizing attribute.
            /// </summary>
            Historizing = 0x00000200,

            /// <summary>
            /// The InverseName attribute.
            /// </summary>
            InverseName = 0x00000400,

            /// <summary>
            /// The IsAbstract attribute.
            /// </summary>
            IsAbstract = 0x00000800,

            /// <summary>
            /// The MinimumSamplingInterval attribute.
            /// </summary>
            MinimumSamplingInterval = 0x00001000,

            /// <summary>
            /// The NodeClass attribute.
            /// </summary>
            NodeClass = 0x00002000,

            /// <summary>
            /// The NodeId attribute.
            /// </summary>
            NodeId = 0x00004000,

            /// <summary>
            /// The Symmetric attribute.
            /// </summary>
            Symmetric = 0x00008000,

            /// <summary>
            /// The UserAccessLevel attribute.
            /// </summary>
            UserAccessLevel = 0x00010000,

            /// <summary>
            /// The UserExecutable attribute.
            /// </summary>
            UserExecutable = 0x00020000,

            /// <summary>
            /// The UserWriteMask attribute.
            /// </summary>
            UserWriteMask = 0x00040000,

            /// <summary>
            /// The ValueRank attribute.
            /// </summary>
            ValueRank = 0x00080000,

            /// <summary>
            /// The WriteMask attribute.
            /// </summary>
            WriteMask = 0x00100000,

            /// <summary>
            /// The Value attribute.
            /// </summary>
            Value = 0x00200000,

            /// <summary>
            /// The SymbolicName for the node.
            /// </summary>
            SymbolicName = 0x00400000,

            /// <summary>
            /// The target of the TypeDefinitionId reference.
            /// </summary>
            TypeDefinitionId = 0x00800000,

            /// <summary>
            /// The target of the HasModellingRule reference.
            /// </summary>
            ModellingRuleId = 0x01000000,

            /// <summary>
            /// The NumericId for the node.
            /// </summary>
            NumericId = 0x02000000,

            /// <summary>
            /// The type of reference between a child and a parent.
            /// </summary>
            ReferenceTypeId = 0x08000000,

            /// <summary>
            /// The source of the HasSubType reference.
            /// </summary>
            SuperTypeId = 0x10000000,

            /// <summary>
            /// The StatusCode associated with the Value attribute.
            /// </summary>
            StatusCode = 0x20000000,

            /// <summary>
            /// The DataTypeDefinition attribute of a DataType Node.
            /// </summary>
            DataTypeDefinition = 0x40000000
        }

        /// <summary>
        /// Returns a mask which indicates which attributes have non-default value.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <returns>A mask the specifies the available attributes.</returns>
        public virtual AttributesToSave GetAttributesToSave(ISystemContext context)
        {
            AttributesToSave attributesToSave = AttributesToSave.None;

            if (!string.IsNullOrEmpty(SymbolicName) &&
                SymbolicName != m_browseName.Name)
            {
                attributesToSave |= AttributesToSave.SymbolicName;
            }

            attributesToSave |= AttributesToSave.NodeClass;

            if (!m_nodeId.IsNull)
            {
                attributesToSave |= AttributesToSave.NodeId;
            }

            if (!m_browseName.IsNull)
            {
                attributesToSave |= AttributesToSave.BrowseName;
            }

            if (!m_displayName.IsNullOrEmpty)
            {
                if (m_browseName.IsNull ||
                    !string.IsNullOrEmpty(m_displayName.Locale) ||
                    m_displayName.Text != m_browseName.Name)
                {
                    attributesToSave |= AttributesToSave.DisplayName;
                }
            }

            if (!m_description.IsNullOrEmpty)
            {
                attributesToSave |= AttributesToSave.Description;
            }

            if (m_writeMask != AttributeWriteMask.None)
            {
                attributesToSave |= AttributesToSave.WriteMask;
            }

            if (m_userWriteMask != AttributeWriteMask.None)
            {
                attributesToSave |= AttributesToSave.UserWriteMask;
            }

            return attributesToSave;
        }

        /// <summary>
        /// Saves object in an binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder to write to.</param>
        /// <param name="attributesToSave">The masks indicating what attributes to write.</param>
        public virtual void Save(
            ISystemContext context,
            BinaryEncoder encoder,
            AttributesToSave attributesToSave)
        {
            encoder.WriteEnumerated(null, NodeClass);

            if ((attributesToSave & AttributesToSave.SymbolicName) != 0)
            {
                encoder.WriteString(null, SymbolicName);
            }

            if ((attributesToSave & AttributesToSave.BrowseName) != 0)
            {
                encoder.WriteQualifiedName(null, m_browseName);
            }

            if ((attributesToSave & AttributesToSave.NodeId) != 0)
            {
                encoder.WriteNodeId(null, m_nodeId);
            }

            if ((attributesToSave & AttributesToSave.DisplayName) != 0)
            {
                encoder.WriteLocalizedText(null, m_displayName);
            }

            if ((attributesToSave & AttributesToSave.Description) != 0)
            {
                encoder.WriteLocalizedText(null, m_description);
            }

            if ((attributesToSave & AttributesToSave.WriteMask) != 0)
            {
                encoder.WriteEnumerated(null, m_writeMask);
            }

            if ((attributesToSave & AttributesToSave.UserWriteMask) != 0)
            {
                encoder.WriteEnumerated(null, m_userWriteMask);
            }
        }

        /// <summary>
        /// Updates the object from a binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder to read from.</param>
        /// <param name="attributesToLoad">The masks indicating what attributes to read.</param>
        public virtual void Update(
            ISystemContext context,
            BinaryDecoder decoder,
            AttributesToSave attributesToLoad)
        {
            if ((attributesToLoad & AttributesToSave.NodeClass) != 0)
            {
                NodeClass = decoder.ReadEnumerated<NodeClass>(null);
            }

            if ((attributesToLoad & AttributesToSave.SymbolicName) != 0)
            {
                SymbolicName = decoder.ReadString(null) ?? string.Empty;
            }

            if ((attributesToLoad & AttributesToSave.BrowseName) != 0)
            {
                SetBrowseNameAndInvalidateParentIndex(decoder.ReadQualifiedName(null));
            }

            if (string.IsNullOrEmpty(SymbolicName) && !m_browseName.IsNull)
            {
                SymbolicName = m_browseName.Name!;
            }

            if ((attributesToLoad & AttributesToSave.NodeId) != 0)
            {
                m_nodeId = decoder.ReadNodeId(null);
            }

            if ((attributesToLoad & AttributesToSave.DisplayName) != 0)
            {
                m_displayName = decoder.ReadLocalizedText(null);
            }

            if (m_displayName.IsNullOrEmpty && !m_browseName.IsNull)
            {
                m_displayName = new LocalizedText(m_browseName.Name);
            }

            if ((attributesToLoad & AttributesToSave.Description) != 0)
            {
                m_description = decoder.ReadLocalizedText(null);
            }

            if ((attributesToLoad & AttributesToSave.WriteMask) != 0)
            {
                m_writeMask = decoder.ReadEnumerated<AttributeWriteMask>(null);
            }

            if ((attributesToLoad & AttributesToSave.UserWriteMask) != 0)
            {
                m_userWriteMask = decoder.ReadEnumerated<AttributeWriteMask>(null);
            }
        }

        /// <summary>
        /// Saves the children in a binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder wrapping the stream to write.</param>
        public virtual void SaveChildren(ISystemContext context, BinaryEncoder encoder)
        {
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            encoder.WriteInt32(null, children.Count);

            for (int ii = 0; ii < children.Count; ii++)
            {
                BaseInstanceState child = children[ii];

                AttributesToSave attributesToSave = child.GetAttributesToSave(context);
                encoder.WriteUInt32(null, (uint)attributesToSave);

                child.Save(context, encoder, attributesToSave);
                child.SaveReferences(context, encoder);
                child.SaveChildren(context, encoder);
            }
        }

        /// <summary>
        /// Loads the children from a binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder to read from.</param>
        public virtual void UpdateChildren(ISystemContext context, BinaryDecoder decoder)
        {
            int count = decoder.ReadInt32(null);

            for (int ii = 0; ii < count; ii++)
            {
                try
                {
                    BaseInstanceState? child = UpdateChild(context, decoder);
                }
                catch (Exception)
                {
                    throw;
                }
            }
        }

        /// <summary>
        /// Reads attributes for the next child found in the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder wrapping the stream to read.</param>
        /// <returns>The updated child.</returns>
        /// <remarks>
        /// The child is created if it does not already exist.
        /// Recursively updates any children of the child.
        /// </remarks>
        protected BaseInstanceState? UpdateChild(ISystemContext context, BinaryDecoder decoder)
        {
            using BinaryDecoder.ChildNodeScope childScope = decoder.EnterChildNode();
            var attributesToLoad = (AttributesToSave)decoder.ReadUInt32(null);
            AttributesToSave encodedAttributes = attributesToLoad;
            string? symbolicName = null;
            QualifiedName browseName = default;

            NodeClass nodeClass = decoder.ReadEnumerated<NodeClass>(null);
            attributesToLoad &= ~AttributesToSave.NodeClass;

            if ((attributesToLoad & AttributesToSave.SymbolicName) != 0)
            {
                symbolicName = decoder.ReadString(null);
                attributesToLoad &= ~AttributesToSave.SymbolicName;
            }

            if ((attributesToLoad & AttributesToSave.BrowseName) != 0)
            {
                browseName = decoder.ReadQualifiedName(null);
                attributesToLoad &= ~AttributesToSave.BrowseName;
            }

            if (string.IsNullOrEmpty(symbolicName) && !browseName.IsNull)
            {
                // This defaults the CHILD's symbolic name. Assigning the
                // property would rename this node after its last child.
                symbolicName = browseName.Name!;
            }

            // check for children defined by the type.
            BaseInstanceState? child = CreateChild(context, browseName);

            if (child != null)
            {
                ApplyBinaryDefaults(child, encodedAttributes);
                child.SymbolicName = symbolicName ?? string.Empty;
                child.BrowseName = browseName;

                // update attributes.
                child.Update(context, decoder, attributesToLoad);

                // update any references.
                child.UpdateReferences(context, decoder);

                // update any children.
                child.UpdateChildren(context, decoder);

                // all done.
                return child;
            }

            // handle unknown child.
            child = UpdateUnknownChild(
                context,
                decoder,
                this,
                attributesToLoad,
                nodeClass,
                symbolicName,
                browseName);

            // add the child.
            if (child != null)
            {
                child.BrowseName = browseName;
                AddChild(child);
            }

            return child;
        }

        /// <summary>
        /// Creates a node and initializes it from the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder.</param>
        /// <returns>The new node.</returns>
        public static NodeState LoadNode(ISystemContext context, BinaryDecoder decoder)
        {
            var attributesToLoad = (AttributesToSave)decoder.ReadUInt32(null);
            string? symbolicName = null;
            QualifiedName browseName = default;

            NodeClass nodeClass = decoder.ReadEnumerated<NodeClass>(null);
            attributesToLoad &= ~AttributesToSave.NodeClass;

            if ((attributesToLoad & AttributesToSave.SymbolicName) != 0)
            {
                symbolicName = decoder.ReadString(null);
                attributesToLoad &= ~AttributesToSave.SymbolicName;
            }

            if ((attributesToLoad & AttributesToSave.BrowseName) != 0)
            {
                browseName = decoder.ReadQualifiedName(null);
                attributesToLoad &= ~AttributesToSave.BrowseName;
            }

            if (string.IsNullOrEmpty(symbolicName) && !browseName.IsNull)
            {
                symbolicName = browseName.Name!;
            }

            // read the node from the stream.
            return LoadUnknownNode(
                context,
                decoder,
                attributesToLoad,
                nodeClass,
                symbolicName,
                browseName);
        }

        /// <summary>
        /// Saves the reference table in a binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder wrapping the stream to write.</param>
        public void SaveReferences(ISystemContext context, BinaryEncoder encoder)
        {
            IReference[]? references = GetReferenceKeys();
            if (references == null || references.Length == 0)
            {
                encoder.WriteInt32(null, -1);
                return;
            }

            encoder.WriteInt32(null, references.Length);

            foreach (IReference reference in references)
            {
                encoder.WriteNodeId(null, reference.ReferenceTypeId);
                encoder.WriteBoolean(null, reference.IsInverse);
                encoder.WriteExpandedNodeId(null, reference.TargetId);
            }
        }

        /// <summary>
        /// Loads the reference table from a binary stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder to read from.</param>
        public void UpdateReferences(ISystemContext context, BinaryDecoder decoder)
        {
            int count = decoder.ReadInt32(null);

            // Collect references to temporary list first to avoid unnecessary locking during the deserialization.
            var references = new List<NodeStateReference>();

            for (int ii = 0; ii < count; ii++)
            {
                NodeId referenceTypeId = decoder.ReadNodeId(null);
                bool isInverse = decoder.ReadBoolean(null);
                ExpandedNodeId targetId = decoder.ReadExpandedNodeId(null);

                references.Add(new NodeStateReference(referenceTypeId, isInverse, targetId));
            }

            lock (m_referencesLock)
            {
                ReferenceDictionary<object?> table = GetWritableReferences();

                foreach (NodeStateReference reference in references)
                {
                    table[reference] = null;
                }
            }
        }

        /// <summary>
        /// Saves the node as XML in a stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder wrapping the stream to write.</param>
        public void SaveAsXml(ISystemContext context, XmlEncoder encoder)
        {
            encoder.Push(SymbolicName, context.NamespaceUris.GetString(BrowseName.NamespaceIndex) ?? string.Empty);

            Save(context, encoder);
            SaveReferences(context, encoder);
            SaveChildren(context, encoder);

            encoder.Pop();
        }

        /// <summary>
        /// Initializes the node from XML in a stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="input">The stream to read.</param>
        public void LoadFromXml(ISystemContext context, TextReader input)
        {
            using var reader = XmlReader.Create(input, CoreUtils.DefaultXmlReaderSettings());
            LoadFromXml(context, reader);
        }

        /// <summary>
        /// Initializes the node from XML in a stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="input">The stream to read.</param>
        public void LoadFromXml(ISystemContext context, Stream input)
        {
            using var reader = XmlReader.Create(input, CoreUtils.DefaultXmlReaderSettings());
            LoadFromXml(context, reader);
        }

        /// <summary>
        /// Initializes the node from XML in a stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="reader">The stream to read.</param>
        /// <exception cref="ServiceResultException"></exception>
        public void LoadFromXml(ISystemContext context, XmlReader reader)
        {
            IServiceMessageContext messageContext = context.AsMessageContext();

            reader.MoveToContent();

            // get the root of the child element.
            var symbolicName = new XmlQualifiedName(reader.LocalName, reader.NamespaceURI);

            // map to a namespace index.
            int namespaceIndex = context.NamespaceUris.GetIndex(symbolicName.Namespace);

            if (namespaceIndex < 0)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Could not resolve namespace uri: {0}",
                    symbolicName.Namespace);
            }

            // initialize browse name.
            SymbolicName = symbolicName.Name;
            BrowseName = new QualifiedName(symbolicName.Name, (ushort)namespaceIndex);

            using var decoder = new XmlDecoder(null, reader, messageContext);
            // check if a namespace table was provided.
            var namespaceUris = new NamespaceTable();

            if (!decoder.LoadStringTable("NamespaceUris", "NamespaceUri", namespaceUris))
            {
                namespaceUris = null;
            }

            // check if a server uri table was provided.
            var serverUris = new StringTable();

            if (!decoder.LoadStringTable("ServerUris", "ServerUri", serverUris))
            {
                serverUris = null;
            }

            // setup the mappings to use during decoding.
            decoder.SetMappingTables(namespaceUris, serverUris);

            // update the node and children.
            Update(context, decoder);
            UpdateReferences(context, decoder);
            UpdateChildren(context, decoder);
        }

        /// <summary>
        /// Initializes the node from XML in a stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder wrapping the stream to read.</param>
        /// <exception cref="ServiceResultException"></exception>
        public void LoadFromXml(ISystemContext context, XmlDecoder decoder)
        {
            // get the name of the child element.
            XmlQualifiedName symbolicName =
                decoder.Peek(XmlNodeType.Element)
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Expecting an XML start element in stream.");

            // map to a namespace index.
            int namespaceIndex = context.NamespaceUris.GetIndex(symbolicName.Namespace);

            if (namespaceIndex < 0)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Could not resolve namespace uri: {0}",
                    symbolicName.Namespace);
            }

            // initialize browse name.
            SymbolicName = symbolicName.Name;
            BrowseName = new QualifiedName(symbolicName.Name, (ushort)namespaceIndex);

            // initialize the node.
            decoder.ReadStartElement();

            Update(context, decoder);
            UpdateReferences(context, decoder);
            UpdateChildren(context, decoder);

            decoder.Skip(symbolicName);
        }

        /// <summary>
        /// Saves the attributes from the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder wrapping the stream to write.</param>
        public virtual void Save(ISystemContext context, XmlEncoder encoder)
        {
            encoder.PushNamespace(Namespaces.OpcUaXsd);

            encoder.WriteEnumerated("NodeClass", NodeClass);

            if (!m_nodeId.IsNull)
            {
                encoder.WriteNodeId("NodeId", m_nodeId);
            }

            if (!m_browseName.IsNull)
            {
                encoder.WriteQualifiedName("BrowseName", m_browseName);
            }

            if (!m_displayName.IsNullOrEmpty)
            {
                if (m_browseName.IsNull ||
                    !string.IsNullOrEmpty(m_displayName.Locale) ||
                    m_browseName.Name != m_displayName.Text)
                {
                    encoder.WriteLocalizedText("DisplayName", m_displayName);
                }
            }

            if (!m_description.IsNullOrEmpty)
            {
                encoder.WriteLocalizedText("Description", m_description);
            }

            if (m_writeMask != AttributeWriteMask.None)
            {
                encoder.WriteEnumerated("WriteMask", m_writeMask);
            }

            if (m_userWriteMask != AttributeWriteMask.None)
            {
                encoder.WriteEnumerated("UserWriteMask", m_userWriteMask);
            }

            encoder.PopNamespace();
        }

        /// <summary>
        /// Updates the attributes from the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder wrapping the stream to read.</param>
        /// <exception cref="ServiceResultException"></exception>
        public virtual void Update(ISystemContext context, XmlDecoder decoder)
        {
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            if (decoder.Peek("NodeClass"))
            {
                NodeClass nodeClass = decoder.ReadEnumerated<NodeClass>("NodeClass");

                if (NodeClass != NodeClass.Unspecified && nodeClass != NodeClass)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unexpected NodeClass in input stream. {0} != {1}",
                        NodeClass,
                        nodeClass);
                }
            }

            if (decoder.Peek("NodeId"))
            {
                NodeId nodeId = decoder.ReadNodeId("NodeId");

                if (!nodeId.IsNull)
                {
                    NodeId = nodeId;
                }
            }

            if (decoder.Peek("BrowseName"))
            {
                QualifiedName browseName = decoder.ReadQualifiedName("BrowseName");

                if (!browseName.IsNull)
                {
                    BrowseName = browseName;
                }
            }

            if (decoder.Peek("DisplayName"))
            {
                DisplayName = decoder.ReadLocalizedText("DisplayName");
            }

            if (m_displayName.IsNullOrEmpty && !m_browseName.IsNull)
            {
                DisplayName = new LocalizedText(m_browseName.Name);
            }

            if (decoder.Peek("Description"))
            {
                Description = decoder.ReadLocalizedText("Description");
            }

            if (decoder.Peek("WriteMask"))
            {
                WriteMask = decoder.ReadEnumerated<AttributeWriteMask>(
                    "WriteMask");
            }

            if (decoder.Peek("UserWriteMask"))
            {
                UserWriteMask = decoder.ReadEnumerated<AttributeWriteMask>(
                    "UserWriteMask");
            }

            decoder.PopNamespace();
        }

        /// <summary>
        /// Saves the children from the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder wrapping the stream to write.</param>
        public virtual void SaveChildren(ISystemContext context, XmlEncoder encoder)
        {
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                BaseInstanceState child = children[ii];

                encoder.Push(
                    child.SymbolicName,
                    context.NamespaceUris.GetString(child.BrowseName.NamespaceIndex) ?? string.Empty);

                child.Save(context, encoder);
                child.SaveReferences(context, encoder);
                child.SaveChildren(context, encoder);

                encoder.Pop();
            }
        }

        /// <summary>
        /// Saves a reference table from an XML stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder wrapping the stream to write.</param>
        public void SaveReferences(ISystemContext context, XmlEncoder encoder)
        {
            IReference[]? references = GetReferenceKeys();
            if (references == null || references.Length == 0)
            {
                return;
            }

            encoder.PushNamespace(Namespaces.OpcUaXsd);

            try
            {
                encoder.Push("References", Namespaces.OpcUaXsd);

                foreach (IReference reference in references)
                {
                    encoder.Push("Reference", Namespaces.OpcUaXsd);

                    if (!reference.ReferenceTypeId.IsNull)
                    {
                        encoder.WriteNodeId("ReferenceTypeId", reference.ReferenceTypeId);
                    }

                    if (reference.IsInverse)
                    {
                        encoder.WriteBoolean("IsInverse", reference.IsInverse);
                    }

                    if (!reference.TargetId.IsNull)
                    {
                        encoder.WriteExpandedNodeId("TargetId", reference.TargetId);
                    }

                    encoder.Pop();
                }

                encoder.Pop();
            }
            finally
            {
                encoder.PopNamespace();
            }
        }

        /// <summary>
        /// Reads attributes for the children from the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder wrapping the stream to read.</param>
        /// <remarks>
        /// Any children found in the stream that do not exist are created and initialized from the stream.
        /// </remarks>
        public virtual void UpdateChildren(ISystemContext context, XmlDecoder decoder)
        {
            // get the first child.
            BaseInstanceState? child = UpdateChild(context, decoder);

            while (child != null)
            {
                // loop until all children are read.
                child = UpdateChild(context, decoder);
            }
        }

        /// <summary>
        /// Loads any additional references from the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder wrapping the stream to read.</param>
        public virtual void UpdateReferences(ISystemContext context, XmlDecoder decoder)
        {
            var references = new ReferenceDictionary<object?>();

            // check if the table exists.
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            if (!decoder.Peek("References"))
            {
                decoder.PopNamespace();
                ReplaceReferences();
                return;
            }

            // read the references.
            decoder.ReadStartElement();

            while (decoder.Peek("Reference"))
            {
                decoder.ReadStartElement();

                NodeId referenceTypeId = default;
                bool isInverse = false;
                ExpandedNodeId targetId = default;

                if (decoder.Peek("ReferenceTypeId"))
                {
                    referenceTypeId = decoder.ReadNodeId("ReferenceTypeId");
                }

                if (decoder.Peek("IsInverse"))
                {
                    isInverse = decoder.ReadBoolean("IsInverse");
                }

                if (decoder.Peek("TargetId"))
                {
                    targetId = decoder.ReadExpandedNodeId("TargetId");
                }

                references[new NodeStateReference(referenceTypeId, isInverse, targetId)] = null;

                decoder.Skip(new XmlQualifiedName("Reference", Namespaces.OpcUaXsd));
            }

            decoder.Skip(new XmlQualifiedName("References", Namespaces.OpcUaXsd));

            decoder.PopNamespace();
            ReplaceReferences();

            void ReplaceReferences()
            {
                lock (m_referencesLock)
                {
                    EnsureReferencesMutable();
                    m_referenceRevision++;
                    if (m_references is not null || references.Count != 0)
                    {
                        m_references = references;
                        m_changeMasks |= NodeStateChangeMasks.References;
                    }
                }
            }
        }

        /// <summary>
        /// Reads attributes for the next child found in the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder wrapping the stream to read.</param>
        /// <returns>The updated child.</returns>
        /// <remarks>
        /// The child is created if it does not already exist.
        /// Recursively updates any children of the child.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        protected BaseInstanceState? UpdateChild(ISystemContext context, XmlDecoder decoder)
        {
            // get the name of the child element.
            XmlQualifiedName? childName = decoder.Peek(XmlNodeType.Element);

            if (childName == null)
            {
                return null;
            }

            // map to a namespace index.
            int namespaceIndex = context.NamespaceUris.GetIndex(childName.Namespace);

            if (namespaceIndex < 0)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Could not resolve namespace uri: {0}",
                    childName.Namespace);
            }

            // move to body.
            decoder.ReadStartElement();

            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // pre-fetch enough information to know what type of node to create.
            NodeClass nodeClass = decoder.ReadEnumerated<NodeClass>("NodeClass");
            NodeId nodeId = decoder.ReadNodeId("NodeId");
            QualifiedName browseName = decoder.ReadQualifiedName("BrowseName");

            decoder.PopNamespace();

            // check for children defined by the type.
            BaseInstanceState? child = CreateChild(context, browseName);

            if (child != null)
            {
                child.SymbolicName = childName.Name;
                child.NodeId = nodeId;
                child.BrowseName = browseName;

                // update attributes.
                child.Update(context, decoder);

                // update any references.
                child.UpdateReferences(context, decoder);

                // update any children.
                child.UpdateChildren(context, decoder);

                // skip to end.
                decoder.Skip(childName);
                return child;
            }

            // handle unknown child.
            child = UpdateUnknownChild(context, decoder, this, childName, nodeClass, browseName);

            // add the child.
            if (child != null)
            {
                child.NodeId = nodeId;
                AddChild(child);
            }

            return child;
        }

        /// <summary>
        /// Creates a node and initializes it from the stream.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder.</param>
        /// <returns>The new node.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public static NodeState? LoadNode(ISystemContext context, XmlDecoder decoder)
        {
            // get the name of the child element.
            XmlQualifiedName? childName = decoder.Peek(XmlNodeType.Element);

            if (childName == null)
            {
                return null;
            }

            // map to a namespace index.
            int namespaceIndex = context.NamespaceUris.GetIndex(childName.Namespace);

            if (namespaceIndex < 0)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Could not resolve namespace uri: {0}",
                    childName.Namespace);
            }

            // move to body.
            decoder.ReadStartElement();

            var browseName = new QualifiedName(childName.Name, (ushort)namespaceIndex);

            // read the node from the stream.
            return LoadUnknownNode(context, decoder, childName, browseName);
        }

        /// <summary>
        /// Updates a child which is not defined by the type definition.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder.</param>
        /// <param name="parent">The parent.</param>
        /// <param name="attributesToLoad">The attributes to load.</param>
        /// <param name="nodeClass">The node class.</param>
        /// <param name="symbolicName">Symbolic name of the node.</param>
        /// <param name="browseName">A name qualified with a namespace.</param>
        /// <returns>An instance of the <see cref="BaseInstanceState"/> type that is a base class for all instance nodes.</returns>
        /// <exception cref="ServiceResultException"></exception>
        private static BaseInstanceState UpdateUnknownChild(
            ISystemContext context,
            BinaryDecoder decoder,
            NodeState? parent,
            AttributesToSave attributesToLoad,
            NodeClass nodeClass,
            string? symbolicName,
            QualifiedName browseName)
        {
            decoder.PushNamespace(Namespaces.OpcUaXsd);
            AttributesToSave encodedAttributes = attributesToLoad |
                AttributesToSave.NodeClass |
                AttributesToSave.SymbolicName |
                AttributesToSave.BrowseName;

            NodeId nodeId = default;
            LocalizedText displayName = default;
            LocalizedText description = default;
            AttributeWriteMask writeMask = AttributeWriteMask.None;
            AttributeWriteMask userWriteMask = AttributeWriteMask.None;
            NodeId referenceTypeId = default;
            NodeId typeDefinitionId = default;

            if ((attributesToLoad & AttributesToSave.NodeId) != 0)
            {
                nodeId = decoder.ReadNodeId(null);
                attributesToLoad &= ~AttributesToSave.NodeId;
            }

            if ((attributesToLoad & AttributesToSave.DisplayName) != 0)
            {
                displayName = decoder.ReadLocalizedText(null);
                attributesToLoad &= ~AttributesToSave.DisplayName;
            }

            if (displayName.IsNullOrEmpty && !browseName.IsNull)
            {
                displayName = new LocalizedText(browseName.Name);
            }

            if ((attributesToLoad & AttributesToSave.Description) != 0)
            {
                description = decoder.ReadLocalizedText(null);
                attributesToLoad &= ~AttributesToSave.Description;
            }

            if ((attributesToLoad & AttributesToSave.WriteMask) != 0)
            {
                writeMask = decoder.ReadEnumerated<AttributeWriteMask>(null);
                attributesToLoad &= ~AttributesToSave.WriteMask;
            }

            if ((attributesToLoad & AttributesToSave.UserWriteMask) != 0)
            {
                userWriteMask = decoder.ReadEnumerated<AttributeWriteMask>(null);
                attributesToLoad &= ~AttributesToSave.UserWriteMask;
            }

            if ((attributesToLoad & AttributesToSave.ReferenceTypeId) != 0)
            {
                referenceTypeId = decoder.ReadNodeId(null);
                attributesToLoad &= ~AttributesToSave.ReferenceTypeId;
            }

            if ((attributesToLoad & AttributesToSave.TypeDefinitionId) != 0)
            {
                typeDefinitionId = decoder.ReadNodeId(null);
                attributesToLoad &= ~AttributesToSave.TypeDefinitionId;
            }

            // get the node factory.
            NodeStateFactory factory = context.NodeStateFactory
                ?? new NodeStateFactory();

            // create the appropriate node.

            if (factory.CreateInstance(
                    context,
                    parent,
                    nodeClass,
                    browseName,
                    referenceTypeId,
                    typeDefinitionId) is not BaseInstanceState child)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Could not load child '{0}', with NodeClass {1}",
                    browseName,
                    nodeClass);
            }

            // initialize the child from the stream.
            child.SymbolicName = symbolicName ?? string.Empty;
            child.NodeId = nodeId;
            child.BrowseName = browseName;
            child.DisplayName = displayName;
            child.Description = description;
            child.WriteMask = writeMask;
            child.UserWriteMask = userWriteMask;
            child.ReferenceTypeId = referenceTypeId;
            child.TypeDefinitionId = typeDefinitionId;

            // update attributes.
            ApplyBinaryDefaults(child, encodedAttributes);
            child.Update(context, decoder, attributesToLoad);

            // update any references.
            child.UpdateReferences(context, decoder);

            // update any children.
            child.UpdateChildren(context, decoder);

            return child;
        }

        /// <summary>
        /// Reads an unknown node from a stream.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static NodeState LoadUnknownNode(
            ISystemContext context,
            BinaryDecoder decoder,
            AttributesToSave attributesToLoad,
            NodeClass nodeClass,
            string? symbolicName,
            QualifiedName browseName)
        {
            // create the appropriate node.
            switch (nodeClass)
            {
                case NodeClass.Variable:
                case NodeClass.Object:
                case NodeClass.Method:
                    return UpdateUnknownChild(
                        context,
                        decoder,
                        null,
                        attributesToLoad,
                        nodeClass,
                        symbolicName,
                        browseName);
                case NodeClass.Unspecified:
                case NodeClass.ObjectType:
                case NodeClass.VariableType:
                case NodeClass.ReferenceType:
                case NodeClass.DataType:
                case NodeClass.View:
                    // get the node factory.
                    NodeStateFactory factory = context.NodeStateFactory
                        ?? new NodeStateFactory();

                    // create the appropriate node.
                    NodeState child =
                        factory.CreateInstance(context, null, nodeClass, browseName, default, default)
                        ?? throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "Could not load node '{0}', with NodeClass {1}",
                            browseName,
                            nodeClass);

                    // update symbolic name.
                    child.SymbolicName = symbolicName ?? string.Empty;
                    child.BrowseName = browseName;

                    // update attributes.
                    ApplyBinaryDefaults(
                        child,
                        attributesToLoad |
                        AttributesToSave.NodeClass |
                        AttributesToSave.SymbolicName |
                        AttributesToSave.BrowseName);
                    child.Update(context, decoder, attributesToLoad);

                    // update any references.
                    child.UpdateReferences(context, decoder);

                    // update any children.
                    child.UpdateChildren(context, decoder);

                    return child;
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected NodeClass {nodeClass}");
            }
        }

        private static void ApplyBinaryDefaults(
            NodeState node,
            AttributesToSave attributesToLoad)
        {
            if ((attributesToLoad & AttributesToSave.SymbolicName) == 0)
            {
                node.SymbolicName = string.Empty;
            }
            if ((attributesToLoad & AttributesToSave.NodeId) == 0)
            {
                node.NodeId = NodeId.Null;
            }
            if ((attributesToLoad & AttributesToSave.BrowseName) == 0)
            {
                node.BrowseName = default;
            }
            if ((attributesToLoad & AttributesToSave.DisplayName) == 0)
            {
                node.DisplayName = default;
            }
            if ((attributesToLoad & AttributesToSave.Description) == 0)
            {
                node.Description = default;
            }
            if ((attributesToLoad & AttributesToSave.WriteMask) == 0)
            {
                node.WriteMask = AttributeWriteMask.None;
            }
            if ((attributesToLoad & AttributesToSave.UserWriteMask) == 0)
            {
                node.UserWriteMask = AttributeWriteMask.None;
            }

            if (node is BaseInstanceState instance)
            {
                if ((attributesToLoad & AttributesToSave.ReferenceTypeId) == 0)
                {
                    instance.ReferenceTypeId = NodeId.Null;
                }
                if ((attributesToLoad & AttributesToSave.TypeDefinitionId) == 0)
                {
                    instance.TypeDefinitionId = NodeId.Null;
                }
                if ((attributesToLoad & AttributesToSave.ModellingRuleId) == 0)
                {
                    instance.ModellingRuleId = NodeId.Null;
                }
                if ((attributesToLoad & AttributesToSave.NumericId) == 0)
                {
                    instance.NumericId = 0;
                }
            }
            if (node is BaseObjectState objectState &&
                (attributesToLoad & AttributesToSave.EventNotifier) == 0)
            {
                objectState.EventNotifier = EventNotifiers.None;
            }
            if (node is BaseVariableState variable)
            {
                if ((attributesToLoad & AttributesToSave.Value) == 0)
                {
                    variable.Value = Variant.Null;
                }
                if ((attributesToLoad & AttributesToSave.StatusCode) == 0)
                {
                    variable.StatusCode = StatusCodes.Good;
                }
                if ((attributesToLoad & AttributesToSave.DataType) == 0)
                {
                    variable.DataType = NodeId.Null;
                }
                if ((attributesToLoad & AttributesToSave.ValueRank) == 0)
                {
                    variable.ValueRank = ValueRanks.Any;
                }
                if ((attributesToLoad & AttributesToSave.ArrayDimensions) == 0)
                {
                    variable.ArrayDimensions = default;
                }
                if ((attributesToLoad & AttributesToSave.AccessLevel) == 0)
                {
                    variable.AccessLevel = 0;
                }
                if ((attributesToLoad & AttributesToSave.UserAccessLevel) == 0)
                {
                    variable.UserAccessLevel = 0;
                }
                if ((attributesToLoad & AttributesToSave.MinimumSamplingInterval) == 0)
                {
                    variable.MinimumSamplingInterval = 0;
                }
                if ((attributesToLoad & AttributesToSave.Historizing) == 0)
                {
                    variable.Historizing = false;
                }
            }
            if (node is MethodState method)
            {
                if ((attributesToLoad & AttributesToSave.Executable) == 0)
                {
                    method.Executable = false;
                }
                if ((attributesToLoad & AttributesToSave.UserExecutable) == 0)
                {
                    method.UserExecutable = false;
                }
            }
            if (node is ViewState view)
            {
                if ((attributesToLoad & AttributesToSave.EventNotifier) == 0)
                {
                    view.EventNotifier = EventNotifiers.None;
                }
                if ((attributesToLoad & AttributesToSave.ContainsNoLoops) == 0)
                {
                    view.ContainsNoLoops = false;
                }
            }
            if (node is BaseTypeState type)
            {
                if ((attributesToLoad & AttributesToSave.SuperTypeId) == 0)
                {
                    type.SuperTypeId = NodeId.Null;
                }
                if ((attributesToLoad & AttributesToSave.IsAbstract) == 0)
                {
                    type.IsAbstract = false;
                }
            }
            if (node is BaseVariableTypeState variableType)
            {
                if ((attributesToLoad & AttributesToSave.Value) == 0)
                {
                    variableType.Value = Variant.Null;
                }
                if ((attributesToLoad & AttributesToSave.DataType) == 0)
                {
                    variableType.DataType = NodeId.Null;
                }
                if ((attributesToLoad & AttributesToSave.ValueRank) == 0)
                {
                    variableType.ValueRank = ValueRanks.Any;
                }
                if ((attributesToLoad & AttributesToSave.ArrayDimensions) == 0)
                {
                    variableType.ArrayDimensions = default;
                }
            }
            if (node is ReferenceTypeState referenceType)
            {
                if ((attributesToLoad & AttributesToSave.InverseName) == 0)
                {
                    referenceType.InverseName = default;
                }
                if ((attributesToLoad & AttributesToSave.Symmetric) == 0)
                {
                    referenceType.Symmetric = false;
                }
            }
            if (node is DataTypeState dataType &&
                (attributesToLoad & AttributesToSave.DataTypeDefinition) == 0)
            {
                dataType.DataTypeDefinition = default;
            }
        }

        /// <summary>
        /// Reads an unknown node from a stream.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static NodeState LoadUnknownNode(
            ISystemContext context,
            XmlDecoder decoder,
            XmlQualifiedName childName,
            QualifiedName browseName)
        {
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // pre-fetch enough information to know what type of node to create.
            NodeClass nodeClass = decoder.ReadEnumerated<NodeClass>("NodeClass");

            decoder.PopNamespace();

            // create the appropriate node.
            switch (nodeClass)
            {
                case NodeClass.Variable:
                case NodeClass.Object:
                case NodeClass.Method:
                    return UpdateUnknownChild(
                        context,
                        decoder,
                        null,
                        childName,
                        nodeClass,
                        browseName);
                case NodeClass.Unspecified:
                case NodeClass.ObjectType:
                case NodeClass.VariableType:
                case NodeClass.ReferenceType:
                case NodeClass.DataType:
                case NodeClass.View:
                    // get the node factory.
                    NodeStateFactory factory = context.NodeStateFactory
                        ?? new NodeStateFactory();

                    // create the appropriate node.
                    NodeState child =
                        factory.CreateInstance(context, null, nodeClass, browseName, default, default)
                        ?? throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "Could not load node '{0}', with NodeClass {1}",
                            browseName,
                            nodeClass);

                    // update symbolic name.
                    child.SymbolicName = childName.Name;

                    // update attributes.
                    child.Update(context, decoder);

                    // update any references.
                    child.UpdateReferences(context, decoder);

                    // update any children.
                    child.UpdateChildren(context, decoder);

                    // skip to the end of the child.
                    decoder.Skip(childName);

                    return child;
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected NodeClass {nodeClass}");
            }
        }

        /// <summary>
        /// Updates a child which is not defined by the type definition.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static BaseInstanceState UpdateUnknownChild(
            ISystemContext context,
            XmlDecoder decoder,
            NodeState? parent,
            XmlQualifiedName childName,
            NodeClass nodeClass,
            QualifiedName browseName)
        {
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // pre-fetch enough information to know what type of node to create.
            NodeId nodeId = decoder.ReadNodeId("NodeId");

            if (decoder.Peek("BrowseName"))
            {
                browseName = decoder.ReadQualifiedName("BrowseName");
            }

            LocalizedText displayName = default;

            if (decoder.Peek("DisplayName"))
            {
                displayName = decoder.ReadLocalizedText("DisplayName");
            }

            if (displayName.IsNullOrEmpty && !browseName.IsNull)
            {
                displayName = new LocalizedText(browseName.Name);
            }

            LocalizedText description = default;

            if (decoder.Peek("Description"))
            {
                description = decoder.ReadLocalizedText("Description");
            }

            AttributeWriteMask writeMask = decoder.ReadEnumerated<AttributeWriteMask>("WriteMask");
            AttributeWriteMask userWriteMask = decoder.ReadEnumerated<AttributeWriteMask>("UserWriteMask");
            NodeId referenceTypeId = decoder.ReadNodeId("ReferenceTypeId");
            NodeId typeDefinitionId = decoder.ReadNodeId("TypeDefinitionId");

            decoder.PopNamespace();

            // get the node factory.
            NodeStateFactory factory = context.NodeStateFactory
                ?? new NodeStateFactory();

            // create the appropriate node.

            if (factory.CreateInstance(
                    context,
                    parent,
                    nodeClass,
                    browseName,
                    referenceTypeId,
                    typeDefinitionId)
                is not BaseInstanceState child)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Could not load child '{0}', with NodeClass {1}",
                    browseName,
                    nodeClass);
            }

            // initialize the child from the stream.
            child.SymbolicName = childName.Name;
            child.NodeId = nodeId;
            child.BrowseName = browseName;
            child.DisplayName = displayName;
            child.Description = description;
            child.WriteMask = writeMask;
            child.UserWriteMask = userWriteMask;
            child.ReferenceTypeId = referenceTypeId;
            child.TypeDefinitionId = typeDefinitionId;

            // update attributes.
            child.Update(context, decoder);

            // update any references.
            child.UpdateReferences(context, decoder);

            // update any children.
            child.UpdateChildren(context, decoder);

            // skip to the end of the child.
            decoder.Skip(childName);

            return child;
        }

        /// <summary>
        /// An event which allows multiple sinks to be notified when the OnStateChanged callback is called.
        /// </summary>
        public event NodeStateChangedHandler? StateChanged;

        /// <summary>
        /// Asynchronous counterpart of <see cref="StateChanged"/>, awaited by
        /// <see cref="ClearChangeMasksAsync"/>.
        /// </summary>
        public event NodeStateChangedAsyncHandler? StateChangedAsync;

        /// <summary>
        /// Called when the Validate method is called
        /// </summary>
        public NodeStateValidateHandler? OnValidate;

        /// <summary>
        /// Called when ClearChangeMasks is called and the ChangeMask is not None.
        /// </summary>
        public NodeStateChangedHandler? OnStateChanged;

        /// <summary>
        /// Asynchronous counterpart of <see cref="OnStateChanged"/>. When set it is awaited by
        /// <see cref="ClearChangeMasksAsync"/>; the synchronous <see cref="ClearChangeMasks"/>
        /// still invokes it but blocks until it completes (only synchronous callers pay that cost).
        /// </summary>
        public NodeStateChangedAsyncHandler? OnStateChangedAsync;

        /// <summary>
        /// Called when a reference gets added to the node
        /// </summary>
        public NodeStateReferenceAdded? OnReferenceAdded;

        /// <summary>
        /// Called when a reference gets removed from the node
        /// </summary>
        public NodeStateReferenceRemoved? OnReferenceRemoved;

        /// <summary>
        /// Called when a node produces an event that needs to be reported.
        /// </summary>
        public NodeStateReportEventHandler? OnReportEvent;

        /// <summary>
        /// Asynchronous counterpart of <see cref="OnReportEvent"/>. When set it is awaited by
        /// <see cref="ReportEventAsync"/>; the synchronous <see cref="ReportEvent"/> still invokes
        /// it but blocks until it completes (only synchronous callers pay that cost).
        /// </summary>
        public NodeStateReportEventAsyncHandler? OnReportEventAsync;

        /// <summary>
        /// Additive observers invoked after live event forwarding completes.
        /// Use this for independent consumers that must not replace
        /// <see cref="OnReportEvent"/> or <see cref="OnReportEventAsync"/>.
        /// </summary>
        public event NodeStateReportEventHandler? EventReported;

        /// <summary>
        /// Called when ClearChangeMasks is called and the ChangeMask is not None.
        /// </summary>
        public NodeStateConditionRefreshEventHandler? OnConditionRefresh;

        /// <summary>
        /// Called after the CreateBrowser method is called.
        /// </summary>
        public NodeStateCreateBrowserEventHandler? OnCreateBrowser;

        /// <summary>
        /// Called after the PopulateBrowser method is called.
        /// </summary>
        public NodeStatePopulateBrowserEventHandler? OnPopulateBrowser;

        /// <summary>
        /// Called when the NodeId attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<NodeId>? OnReadNodeId;

        /// <summary>
        /// Called when the NodeId attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<NodeId>? OnWriteNodeId;

        /// <summary>
        /// Called when the NodeClass attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<NodeClass>? OnReadNodeClass;

        /// <summary>
        /// Called when the NodeClass attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<NodeClass>? OnWriteNodeClass;

        /// <summary>
        /// Called when the BrowseName attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<QualifiedName>? OnReadBrowseName;

        /// <summary>
        /// Called when the BrowseName attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<QualifiedName>? OnWriteBrowseName;

        /// <summary>
        /// Called when the DisplayName attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<LocalizedText>? OnReadDisplayName;

        /// <summary>
        /// Called when the DisplayName attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<LocalizedText>? OnWriteDisplayName;

        /// <summary>
        /// Called when the Description attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<LocalizedText>? OnReadDescription;

        /// <summary>
        /// Called when the Description attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<LocalizedText>? OnWriteDescription;

        /// <summary>
        /// Called when the WriteMask attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<AttributeWriteMask>? OnReadWriteMask;

        /// <summary>
        /// Called when the WriteMask attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<AttributeWriteMask>? OnWriteWriteMask;

        /// <summary>
        /// Called when the UserWriteMask attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<AttributeWriteMask>? OnReadUserWriteMask;

        /// <summary>
        /// Called when the UserWriteMask attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<AttributeWriteMask>? OnWriteUserWriteMask;

        /// <summary>
        /// Called when the RolePermissions attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? OnReadRolePermissions;

        /// <summary>
        /// Called when the RolePermissions attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? OnWriteRolePermissions;

        /// <summary>
        /// Called when the UserRolePermissions attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? OnReadUserRolePermissions;

        /// <summary>
        /// Called when the UserRolePermissions attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? OnWriteUserRolePermissions;

        /// <summary>
        /// Called when the AccessRestrictions attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<AccessRestrictionType?>? OnReadAccessRestrictions;

        /// <summary>
        /// Called when the AccessRestrictions attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<AccessRestrictionType?>? OnWriteAccessRestrictions;

        /// <summary>
        /// Returns the root node if the node is part of an instance hierarchy.
        /// </summary>
        public NodeState GetHierarchyRoot()
        {
            // only instance nodes can be part of a hierarchy.

            if ((this is not BaseInstanceState instance) || instance.Parent == null)
            {
                return this;
            }

            // find the root.
            NodeState root = instance.Parent;

            while (true)
            {
                // CA1508: `next` can legitimately be null when `root` is a NodeState that does
                // not derive from BaseInstanceState (e.g. an ObjectTypeState root). The
                // analyzer's flow tracking misses this entry-time possibility.
#pragma warning disable CA1508
                if (root is not BaseInstanceState next || next.Parent == null)
#pragma warning restore CA1508
                {
                    return root;
                }

                root = next.Parent;
            }
        }

        /// <summary>
        /// True if events produced by the instance are being monitored.
        /// </summary>
        public bool AreEventsMonitored => Volatile.Read(ref m_areEventsMonitored) > 0;

        /// <summary>
        /// True if the node and its children have been initialized.
        /// </summary>
        public bool Initialized { get; set; }

        /// <summary>
        /// True if the node has completed its create lifecycle.
        /// </summary>
        /// <remarks>
        /// <see cref="Delete"/> resets this state. Removing a node from a node
        /// manager without deleting the instance does not.
        /// </remarks>
        public bool IsCreated { get; private set; }

        /// <summary>
        /// True if the node must be validated with the underlying system before use.
        /// </summary>
        public bool ValidationRequired => OnValidate != null;

        /// <summary>
        /// Sets the flag which indicates whether event are being monitored for the instance and its children.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="areEventsMonitored">True if monitoring is active.</param>
        /// <param name="includeChildren">Whether to recursively set the flag on any children.</param>
        public void SetAreEventsMonitored(
            ISystemContext context,
            bool areEventsMonitored,
            bool includeChildren)
        {
            if (!includeChildren)
            {
                ChangeEventMonitorCount(areEventsMonitored);
                return;
            }

            // propagate monitoring flag to children and target notifiers.
            var walk = SubtreeWalk.Rent();
            try
            {
                walk.Push(this);
                while (walk.TryPop(out NodeState node, out bool childrenVisited))
                {
                    if (!childrenVisited)
                    {
                        if (!walk.MarkVisited(node))
                        {
                            continue;
                        }
                        node.ChangeEventMonitorCount(areEventsMonitored);
                        if (walk.PushChildren(context, node, revisit: true))
                        {
                            continue;
                        }
                    }
                    // the notifiers are read after the children were visited: an override of
                    // GetChildren may change them.
                    walk.PushNotifierTargets(node);
                }
            }
            finally
            {
                SubtreeWalk.Return(walk);
            }
        }

        /// <summary>
        /// Counts one more or one less monitor of the events of this node.
        /// </summary>
        private void ChangeEventMonitorCount(bool increment)
        {
            if (increment)
            {
                Interlocked.Increment(ref m_areEventsMonitored);
                return;
            }

            // Clamp-at-zero: decrement only when the counter is positive, using a
            // compare-exchange loop so concurrent decrements cannot push the value
            // below zero and concurrent increments are not lost.
            int current;
            do
            {
                current = Volatile.Read(ref m_areEventsMonitored);
                if (current <= 0)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref m_areEventsMonitored, current - 1, current) != current);
        }

        /// <summary>
        /// Reports an event produced by the node.
        /// </summary>
        /// <remarks>
        /// A derived override may run for each parent or inverse-notifier path reaching this node.
        /// The base implementation tracks visited nodes to suppress repeated sink delivery during propagation.
        /// When the caller retains a serialization gate while reporting an event, synchronous sinks must not
        /// block on work that needs the same gate. The synchronous path also waits for asynchronous sinks,
        /// which must not await such work.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="e">The event to report.</param>
        public virtual void ReportEvent(ISystemContext context, IFilterTarget e)
        {
            bool entered = TryBeginEventReport(e, out IDisposable scope);
            using (scope)
            {
                if (!entered)
                {
                    return;
                }
                ReportEventCore(context, e);
            }
        }

        /// <summary>
        /// Reports one visited node to its sinks and inverse notifiers within the current event propagation.
        /// </summary>
        protected void ReportEventCore(ISystemContext context, IFilterTarget e)
        {
            OnReportEvent?.Invoke(context, this, e);

            // Drive an asynchronous report sink too, so a node whose only report sink is
            // asynchronous is still notified when the synchronous API is used. Completes inline
            // in the common case; a genuinely asynchronous sink blocks here - only synchronous
            // callers pay that cost.
            NodeStateReportEventAsyncHandler? onReportEventAsync = OnReportEventAsync;
            if (onReportEventAsync != null)
            {
                if (SynchronizationContext.Current == null)
                {
                    // No ambient synchronization context (the normal server case): drive inline
                    // and block only on the rare genuinely-asynchronous sink.
                    ValueTask report = onReportEventAsync(context, this, e, default);
                    if (!report.IsCompletedSuccessfully)
                    {
                        report.AsTask().GetAwaiter().GetResult();
                    }
                }
                else
                {
                    // A synchronization context is present (e.g. a UI / legacy ASP.NET thread):
                    // run the sink on the thread pool so a context-capturing continuation cannot
                    // deadlock the blocking wait below.
                    ScheduleReportEventAsync(onReportEventAsync, context, this, e)
                        .GetAwaiter().GetResult();
                }
            }

            List<Notifier>? notifiers = null;
            Lock? nl = Volatile.Read(ref m_notifiersLock);
            if (nl != null)
            {
                lock (nl)
                {
                    notifiers = m_notifiers != null ? [.. m_notifiers] : null;
                }
            }

            // report event to notifier sources.
            if (notifiers != null)
            {
                for (int ii = 0; ii < notifiers.Count; ii++)
                {
                    NodeState? node = notifiers[ii].Node;
                    if (notifiers[ii].IsInverse && node != null)
                    {
                        node.ReportEvent(context, e);
                    }
                }
            }
            EventReported?.Invoke(context, this, e);
        }

        /// <summary>
        /// Reports an event through the asynchronous path, awaiting asynchronous report sinks
        /// (see <see cref="OnReportEventAsync"/>) and inverse notifiers. Synchronous sinks are
        /// still invoked directly.
        /// </summary>
        /// <remarks>
        /// This method does not invoke overrides of <see cref="ReportEvent"/>. A subclass that
        /// customizes synchronous event reporting must also override this method to apply that
        /// customization to asynchronous calls.
        /// A derived override may run for each parent or inverse-notifier path reaching this node.
        /// The base implementation tracks visited nodes to suppress repeated sink delivery during propagation.
        /// When the caller retains a serialization gate while invoking or awaiting this method, report-event sinks
        /// must not await or synchronously block on an operation that needs the same gate.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="e">The event to report.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public virtual async ValueTask ReportEventAsync(
            ISystemContext context,
            IFilterTarget e,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool entered = TryBeginEventReport(e, out IDisposable scope);
            using (scope)
            {
                if (!entered)
                {
                    return;
                }
                await ReportEventCoreAsync(context, e, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Awaits one visited node's sinks and inverse notifiers within the current event propagation.
        /// </summary>
        protected async ValueTask ReportEventCoreAsync(
            ISystemContext context,
            IFilterTarget e,
            CancellationToken cancellationToken)
        {
            OnReportEvent?.Invoke(context, this, e);

            NodeStateReportEventAsyncHandler? onReportEventAsync = OnReportEventAsync;
            if (onReportEventAsync != null)
            {
                await onReportEventAsync(context, this, e, cancellationToken).ConfigureAwait(false);
            }

            List<Notifier>? notifiers = null;
            Lock? nl = Volatile.Read(ref m_notifiersLock);
            if (nl != null)
            {
                lock (nl)
                {
                    notifiers = m_notifiers != null ? [.. m_notifiers] : null;
                }
            }

            // report event to notifier sources.
            if (notifiers != null)
            {
                for (int ii = 0; ii < notifiers.Count; ii++)
                {
                    NodeState? node = notifiers[ii].Node;
                    if (notifiers[ii].IsInverse && node != null)
                    {
                        await node.ReportEventAsync(context, e, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            EventReported?.Invoke(context, this, e);
        }

        /// <summary>
        /// Adds a notifier relationship to the node.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="referenceTypeId">The type of reference (HasEventSource is used if null specified).</param>
        /// <param name="isInverse">True for an inverse reference.</param>
        /// <param name="target">The target of the reference.</param>
        public virtual void AddNotifier(
            ISystemContext context,
            NodeId referenceTypeId,
            bool isInverse,
            NodeState? target)
        {
            if (referenceTypeId.IsNull)
            {
                referenceTypeId = ReferenceTypeIds.HasEventSource;
            }

            // ensure duplicate references are not left over from the model design.
            if (target != null && !target.NodeId.IsNull)
            {
                RemoveReference(referenceTypeId, isInverse, target.NodeId);
            }

            lock (GetOrCreateNotifiersLock())
            {
                m_notifiers ??= [];

                // check for existing reference.
                Notifier? entry = null;

                for (int ii = 0; ii < m_notifiers.Count; ii++)
                {
                    if (ReferenceEquals(m_notifiers[ii].Node, target))
                    {
                        entry = m_notifiers[ii];
                        break;
                    }
                }

                if (entry == null)
                {
                    entry = new Notifier();
                    m_notifiers.Add(entry);
                }

                // save the notifier.
                entry.ReferenceTypeId = referenceTypeId;
                entry.IsInverse = isInverse;
                entry.Node = target;
            }
        }

        /// <summary>
        /// Removes a notifier relationship from the node.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="target">The target of the notifier relationship.</param>
        /// <param name="bidirectional">Whether the inverse relationship should be removed from the target.</param>
        public virtual void RemoveNotifier(
            ISystemContext context,
            NodeState target,
            bool bidirectional)
        {
            NodeState? nodeState = null;

            // Fast path: if m_notifiersLock is null no AddNotifier has ever run, so
            // there is nothing to remove.  Acquiring (or creating) the lock in that case
            // would permanently materialise a Lock object and break the invariant relied
            // on by the read-only snapshot paths.
            Lock? nl = Volatile.Read(ref m_notifiersLock);
            if (nl != null)
            {
                lock (nl)
                {
                    if (m_notifiers != null)
                    {
                        for (int ii = 0; ii < m_notifiers.Count; ii++)
                        {
                            Notifier entry = m_notifiers[ii];

                            if (ReferenceEquals(entry.Node, target))
                            {
                                nodeState = entry.Node;
                                m_notifiers.RemoveAt(ii);
                                break;
                            }
                        }

                        if (m_notifiers.Count == 0)
                        {
                            m_notifiers = null;
                        }
                    }
                }
            }

            if (nodeState != null && bidirectional)
            {
                nodeState.RemoveNotifier(context, this, false);
            }
        }

        /// <summary>
        /// Populates a list with the notifiers that belong to the node.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="notifiers">The list of notifiers to populate.</param>
        public virtual void GetNotifiers(ISystemContext context, IList<Notifier> notifiers)
        {
            Lock? nl = Volatile.Read(ref m_notifiersLock);
            if (nl == null)
            {
                return;
            }

            lock (nl)
            {
                if (m_notifiers != null)
                {
                    foreach (Notifier notifier in m_notifiers)
                    {
                        notifiers.Add(notifier);
                    }
                }
            }
        }

        /// <summary>
        /// Returns any notifiers with the specified notifier type (NodeId) and direction.
        /// </summary>
        public virtual void GetNotifiers(
            ISystemContext context,
            IList<Notifier> notifiers,
            NodeId notifierTypeId,
            bool isInverse)
        {
            Lock? nl = Volatile.Read(ref m_notifiersLock);
            if (nl == null)
            {
                return;
            }

            lock (nl)
            {
                if (m_notifiers != null)
                {
                    foreach (Notifier notifier in m_notifiers)
                    {
                        if (isInverse == notifier.IsInverse &&
                            notifier.ReferenceTypeId == notifierTypeId)
                        {
                            notifiers.Add(notifier);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Returns the last event produced for any conditions belonging to the node or its children.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="events">The list of condition events to return.</param>
        /// <param name="includeChildren">Whether to recursively report events for the children.</param>
        public virtual void ConditionRefresh(
            ISystemContext context,
            List<IFilterTarget> events,
            bool includeChildren)
        {
            OnConditionRefresh?.Invoke(context, this, events);

            if (includeChildren)
            {
                // request events from children and notifier targets.
                ConditionRefreshWalk.RefreshDescendants(context, this, events);
            }
        }

        /// <summary>
        /// Returns the method with the specified NodeId or MethodDeclarationId.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="methodId">The identifier for the method to find.</param>
        /// <returns>Returns the method. Null if no method found.</returns>
        public virtual MethodState? FindMethod(ISystemContext context, NodeId methodId)
        {
            // every Call looks its method up here.
            List<BaseInstanceState> children = RentChildrenList();
            GetChildren(context, children);

            MethodState? found = null;
            for (int ii = 0; ii < children.Count; ii++)
            {
                if (children[ii] is MethodState method &&
                    (method.NodeId == methodId || method.MethodDeclarationId == methodId))
                {
                    found = method;
                    break;
                }
            }

            ReturnChildrenList(children);
            return found;
        }

        /// <summary>
        /// Sets the specified bits in the change masks (ORs with the current bits).
        /// </summary>
        public void UpdateChangeMasks(NodeStateChangeMasks changeMasks)
        {
            if ((changeMasks & NodeStateChangeMasks.Deleted) != 0)
            {
                InvalidatePermissionVerdicts();
            }
            m_changeMasks |= changeMasks;
        }

        /// <summary>
        /// Clears the change masks.
        /// </summary>
        /// <remarks>
        /// When the caller retains a serialization gate while clearing change masks, synchronous sinks must not block
        /// on work that needs the same gate. This method also waits for asynchronous sinks, which must not await such
        /// work.
        /// </remarks>
        /// <param name="context">The context that describes how access the system containing the data..</param>
        /// <param name="includeChildren">if set to <c>true</c> clear masks recursively for all children..</param>
        public void ClearChangeMasks(ISystemContext context, bool includeChildren)
        {
            if (includeChildren)
            {
                var walk = SubtreeWalk.Rent();
                try
                {
                    walk.PushChildren(context, this, revisit: false);
                    while (walk.TryPop(out NodeState node, out bool childrenVisited))
                    {
                        if (childrenVisited || !walk.PushChildren(context, node, revisit: true))
                        {
                            node.ReportChangeMasks(context);
                        }
                    }
                }
                finally
                {
                    SubtreeWalk.Return(walk);
                }
            }

            ReportChangeMasks(context);
        }

        /// <summary>
        /// Reports and clears the pending change masks of this node only.
        /// </summary>
        private void ReportChangeMasks(ISystemContext context)
        {
            // take the reported bits before dispatching, so a change made while the
            // handlers run (by another writer or by a handler) keeps its bit and is
            // reported by the next call instead of being wiped afterwards.
            ReportChangeMasks(context, TakeChangeMasks());
        }

        /// <summary>
        /// Reports change masks the caller took from this node, for example in the lock it changed the node in. So
        /// it reports no change another thread makes afterwards.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="changeMasks">The result of <see cref="TakeChangeMasks"/>.</param>
        internal void ReportChangeMasks(ISystemContext context, NodeStateChangeMasks changeMasks)
        {
            if (changeMasks != NodeStateChangeMasks.None)
            {
                IPublishedValueObserver[]? observers = null;
                try
                {
                    OnStateChanged?.Invoke(context, this, changeMasks);
                    StateChanged?.Invoke(context, this, changeMasks);
                    if ((changeMasks & NodeStateChangeMasks.Value) != 0 && HasValueObservers)
                    {
                        observers = CaptureValue(context);
                    }
                    RaiseAsynchronousSinks(context, changeMasks);
                }
                catch
                {
                    // not reported: keep the bits for the next call.
                    RestoreChangeMasks(changeMasks);
                    throw;
                }
                finally
                {
                    ReportCapturedValue(observers);
                }
            }
        }

        /// <summary>
        /// Atomically takes (reads and clears) the pending change masks. A bit set by a
        /// concurrent setter is either taken here or stays set for the next call; it is
        /// never lost as with a plain read followed by <c>&amp;=</c>.
        /// </summary>
        internal NodeStateChangeMasks TakeChangeMasks()
        {
            ref int bits = ref Unsafe.As<NodeStateChangeMasks, int>(ref m_changeMasks);
            return (NodeStateChangeMasks)Interlocked.Exchange(ref bits, 0);
        }

        /// <summary>
        /// Atomically sets the change masks that were taken but could not be reported.
        /// </summary>
        private void RestoreChangeMasks(NodeStateChangeMasks changeMasks)
        {
            ref int bits = ref Unsafe.As<NodeStateChangeMasks, int>(ref m_changeMasks);
            int current = Volatile.Read(ref bits);

            while (true)
            {
                int previous = Interlocked.CompareExchange(
                    ref bits,
                    current | (int)changeMasks,
                    current);

                if (previous == current)
                {
                    return;
                }

                current = previous;
            }
        }

        /// <summary>
        /// Whether something evaluates the published values of this node.
        /// </summary>
        private protected virtual bool HasValueObservers => false;

        /// <summary>
        /// Reads the value and gives it to the observers before the asynchronous sinks run.
        /// </summary>
        /// <param name="context">The context of the publication.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>
        /// The observers for <see cref="ReportCapturedValue"/>, or null if there are none.
        /// </returns>
        private protected virtual ValueTask<IPublishedValueObserver[]?> CaptureValueAsync(
            ISystemContext context, CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Lets the observers evaluate the value they got, whether the asynchronous sinks succeeded or not.
        /// </summary>
        private protected static void ReportCapturedValue(IPublishedValueObserver[]? observers)
        {
            foreach (IPublishedValueObserver observer in observers ?? [])
            {
                observer.OnValuePublished();
            }
        }

        /// <summary>
        /// Reads the value for <see cref="ClearChangeMasks"/>, which waits for an asynchronous value source.
        /// </summary>
        private IPublishedValueObserver[]? CaptureValue(ISystemContext context)
        {
            if (SynchronizationContext.Current != null)
            {
                return Task.Run(() => CaptureValueAsync(context, CancellationToken.None).AsTask())
                    .GetAwaiter().GetResult();
            }
            ValueTask<IPublishedValueObserver[]?> observers = CaptureValueAsync(context, CancellationToken.None);
            return observers.IsCompletedSuccessfully
                ? observers.Result
                : observers.AsTask().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Invokes the asynchronous state-changed sinks for <see cref="ClearChangeMasks"/>.
        /// </summary>
        private void RaiseAsynchronousSinks(ISystemContext context, NodeStateChangeMasks changeMasks)
        {
            // Drive any asynchronous sinks too, so a node whose only state-changed sink is
            // asynchronous (for example a monitored-item manager) is still notified when the
            // synchronous API is used. Completes inline in the common case; a genuinely
            // asynchronous sink blocks here - only synchronous callers pay that cost.
            if (OnStateChangedAsync != null || StateChangedAsync != null)
            {
                if (SynchronizationContext.Current == null)
                {
                    // No ambient synchronization context (the normal server case): drive inline
                    // and block only on the rare genuinely-asynchronous sink.
                    ValueTask raise = RaiseStateChangedAsync(context, changeMasks, default);
                    if (!raise.IsCompletedSuccessfully)
                    {
                        raise.AsTask().GetAwaiter().GetResult();
                    }
                }
                else
                {
                    // A synchronization context is present (e.g. a UI / legacy ASP.NET thread):
                    // run the sinks on the thread pool so a context-capturing continuation
                    // cannot deadlock the blocking wait below.
                    Task.Run(() =>
                        RaiseStateChangedAsync(context, changeMasks, CancellationToken.None)
                            .AsTask())
                        .GetAwaiter().GetResult();
                }
            }
        }

        /// <summary>
        /// Asynchronously clears the change masks, awaiting asynchronous state-changed sinks
        /// (see <see cref="OnStateChangedAsync"/> / <see cref="StateChangedAsync"/>). Synchronous sinks run inline
        /// and may block the caller.
        /// </summary>
        /// <remarks>
        /// When the caller retains a serialization gate while invoking or awaiting this method, state-change sinks
        /// must not await or synchronously block on an operation that needs the same gate.
        /// Nodes bound for asynchronous notification dispatch retain notification admission throughout each
        /// traversal, even when no masks were pending at entry. Their dispatch rejects synchronous writes and
        /// permits nested asynchronous writes from the state-change sink.
        /// </remarks>
        /// <param name="context">The context that describes how to access the system containing the data.</param>
        /// <param name="includeChildren">if set to <c>true</c> clear masks recursively for all children.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public ValueTask ClearChangeMasksAsync(
            ISystemContext context,
            bool includeChildren,
            CancellationToken cancellationToken = default)
        {
            if (TryGetNotificationExecutor(out NodeWriteOperationExecutor? executor))
            {
                return ClearChangeMasksThroughExecutorAsync(executor, context, includeChildren, cancellationToken);
            }

            return ClearChangeMasksCoreAsync(context, includeChildren, cancellationToken);
        }

        /// <summary>
        /// Gets the executor the change-mask notifications of this node are dispatched through.
        /// </summary>
        private bool TryGetNotificationExecutor([NotNullWhen(true)] out NodeWriteOperationExecutor? executor)
        {
            executor = Volatile.Read(ref m_asynchronousChangeMaskNotifications) != 0
                ? m_writeOperationExecutor
                : null;
            return executor != null;
        }

        /// <summary>
        /// Runs the change-mask clear through the bound executor. A separate method, so the closure
        /// over the arguments is only allocated when an executor is bound, not on every clear.
        /// </summary>
        private ValueTask ClearChangeMasksThroughExecutorAsync(
            NodeWriteOperationExecutor executor,
            ISystemContext context,
            bool includeChildren,
            CancellationToken cancellationToken)
        {
            return executor.ExecuteNotificationsAsync(
                ct => ClearChangeMasksCoreAsync(context, includeChildren, ct),
                cancellationToken);
        }

        /// <summary>
        /// Clears change masks and awaits state-change sinks without acquiring notification admission.
        /// </summary>
        /// <param name="context">The context that describes how to access the system containing the data.</param>
        /// <param name="includeChildren">Whether to clear masks recursively for all children.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private ValueTask ClearChangeMasksCoreAsync(
            ISystemContext context,
            bool includeChildren,
            CancellationToken cancellationToken)
        {
            if (includeChildren)
            {
                var walk = SubtreeWalk.Rent();
                if (walk.PushChildren(context, this, revisit: false))
                {
                    return ClearSubtreeChangeMasksAsync(walk, context, cancellationToken);
                }
                SubtreeWalk.Return(walk);
            }

            return ReportChangeMasksAsync(context, cancellationToken);
        }

        /// <summary>
        /// Clears the change masks of the descendants in the walk and then those of this node.
        /// A separate method, so that a node without children needs no walk.
        /// </summary>
        /// <param name="walk">The walk, with the children of this node. The method returns it.</param>
        /// <param name="context">The context that describes how to access the system containing the data.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask ClearSubtreeChangeMasksAsync(
            SubtreeWalk walk,
            ISystemContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                while (walk.TryPop(out NodeState node, out bool childrenVisited))
                {
                    if (!childrenVisited)
                    {
                        if (node.TryGetNotificationExecutor(out _))
                        {
                            // the node keeps its notification admission while its own
                            // descendants are visited, so this call is nested. Continue a
                            // deep nesting on the stack of another thread.
                            if (HasSufficientStack())
                            {
                                await node.ClearChangeMasksAsync(context, true, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            else
                            {
                                await node.ClearSubtreeOnAnotherStackAsync(context, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            if (!HasSufficientStack())
                            {
                                // the nested calls complete each other on one stack.
                                await Task.Yield();
                            }
                            continue;
                        }
                        if (walk.PushChildren(context, node, revisit: true))
                        {
                            continue;
                        }
                    }
                    if (node.ChangeMasks != NodeStateChangeMasks.None)
                    {
                        await node.ReportChangeMasksAsync(context, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                // may run on another thread than the rent after an await; the walk is
                // owned by this call until here, so it can go to whichever thread it is on.
                SubtreeWalk.Return(walk);
            }

            await ReportChangeMasksAsync(context, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Clears the change masks of this node and its descendants on a thread pool thread. A
        /// separate method, so the closure over the arguments is only allocated when it is needed.
        /// </summary>
        private Task ClearSubtreeOnAnotherStackAsync(ISystemContext context, CancellationToken cancellationToken)
        {
            return Task.Run(
                () => ClearChangeMasksAsync(context, true, cancellationToken).AsTask(),
                CancellationToken.None);
        }

        /// <summary>
        /// Reports and clears the pending change masks of this node only, awaiting the
        /// asynchronous state-changed sinks.
        /// </summary>
        private async ValueTask ReportChangeMasksAsync(
            ISystemContext context,
            CancellationToken cancellationToken)
        {
            // take the reported bits before dispatching (see ReportChangeMasks).
            NodeStateChangeMasks changeMasks = TakeChangeMasks();

            if (changeMasks != NodeStateChangeMasks.None)
            {
                IPublishedValueObserver[]? observers = null;
                try
                {
                    OnStateChanged?.Invoke(context, this, changeMasks);
                    StateChanged?.Invoke(context, this, changeMasks);
                    if ((changeMasks & NodeStateChangeMasks.Value) != 0 && HasValueObservers)
                    {
                        observers = await CaptureValueAsync(context, cancellationToken).ConfigureAwait(false);
                    }
                    await RaiseStateChangedAsync(context, changeMasks, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // not reported: keep the bits for the next call.
                    RestoreChangeMasks(changeMasks);
                    throw;
                }
                finally
                {
                    ReportCapturedValue(observers);
                }
            }
        }

        /// <summary>
        /// Awaits the asynchronous state-changed sinks (<see cref="OnStateChangedAsync"/> and every
        /// sink registered on the <see cref="StateChangedAsync"/> event) in registration order.
        /// </summary>
        private async ValueTask RaiseStateChangedAsync(
            ISystemContext context,
            NodeStateChangeMasks changeMasks,
            CancellationToken cancellationToken)
        {
            NodeStateChangedAsyncHandler? onStateChangedAsync = OnStateChangedAsync;
            if (onStateChangedAsync != null)
            {
                await onStateChangedAsync(context, this, changeMasks, cancellationToken)
                    .ConfigureAwait(false);
            }

            NodeStateChangedAsyncHandler? stateChangedAsync = StateChangedAsync;
            if (stateChangedAsync != null)
            {
                foreach (Delegate handler in stateChangedAsync.GetInvocationList())
                {
                    await ((NodeStateChangedAsyncHandler)handler)(
                        context, this, changeMasks, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Recursively sets the status code and timestamp for the node and all child variables.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="statusCode">The status code.</param>
        /// <param name="timestamp">The timestamp. Not updated if set to DateTime.Min</param>
        public virtual void SetStatusCode(
            ISystemContext context,
            StatusCode statusCode,
            DateTimeUtc timestamp)
        {
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                children[ii].SetStatusCode(context, statusCode, timestamp);
            }
        }

        /// <summary>
        /// Called before a node is created.
        /// </summary>
        protected virtual void OnBeforeCreate(ISystemContext context, NodeState node)
        {
            // defined by the sub-class.
        }

        /// <summary>
        /// Called before the ids are assigned to the node and its children.
        /// </summary>
        protected virtual void OnBeforeAssignNodeIds(ISystemContext context)
        {
            // defined by the sub-class.
        }

        /// <summary>
        /// Called after a node is created.
        /// </summary>
        protected virtual void OnAfterCreate(ISystemContext context, NodeState node, CancellationToken ct = default)
        {
            // defined by the sub-class.
        }

        /// <summary>
        /// Called before the node is deleted.
        /// </summary>
        protected virtual void OnBeforeDelete(ISystemContext context)
        {
            // must be defined by the sub-class.
        }

        /// <summary>
        /// Called after the object is deleted.
        /// </summary>
        protected virtual void OnAfterDelete(ISystemContext context)
        {
            // must be defined by the sub-class.
        }

        /// <summary>
        /// Creates a node with default values and assigns new node ids to it and all children.
        /// </summary>
        public virtual void Create(
            ISystemContext context,
            NodeId nodeId,
            QualifiedName browseName,
            LocalizedText displayName,
            bool assignNodeIds)
        {
            Initialize(context);

            // Call OnBeforeCreate on all children.
            CallOnBeforeCreate(context, true, default);

            // override node id.
            if (!nodeId.IsNull)
            {
                NodeId = nodeId;
            }

            // set defaults for names.
            if (!browseName.IsNull)
            {
                SymbolicName = browseName.Name!;
                BrowseName = browseName;
                DisplayName = new LocalizedText(browseName.Name);
            }

            // override display name.
            if (!displayName.IsNullOrEmpty)
            {
                DisplayName = displayName;
            }

            CreateInternal(context, assignNodeIds, true, default);
        }

        /// <summary>
        /// Internal create sequence without node assignments
        /// </summary>
        private void CreateInternal(
            ISystemContext context,
            bool assignNodeIds,
            bool forceCreateLifecycle,
            CancellationToken ct)
        {
            // get all children.
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            if (assignNodeIds)
            {
                // Call CallOnAssignNodeIds on all children.
                CallOnBeforeAssignNodeIds(context, children);

                // assign the node ids.
                var mappingTable = new Dictionary<NodeId, NodeId>();
                AssignNodeIds(context, children, mappingTable);

                // update the reference targets.
                UpdateReferenceTargets(context, children, mappingTable);
            }

            CallOnAfterCreate(context, children, forceCreateLifecycle, ct);

            const int maxLifecycleCompletionPasses = 100;
            for (int pass = 0; HasUncreatedNodes(context); pass++)
            {
                if (pass >= maxLifecycleCompletionPasses)
                {
                    throw new InvalidOperationException(
                        "The node create lifecycle did not converge because lifecycle callbacks " +
                        "kept adding uncreated nodes.");
                }

                ct.ThrowIfCancellationRequested();
                CallOnBeforeCreate(context, false, ct);
                CallOnAfterCreate(context, null, false, ct);
            }

            ClearChangeMasks(context, true);
        }

        private bool HasUncreatedNodes(ISystemContext context)
        {
            if (!IsCreated)
            {
                return true;
            }

            var walk = SubtreeWalk.Rent();
            try
            {
                walk.PushChildren(context, this, revisit: false);
                while (walk.TryPop(out NodeState node, out _))
                {
                    if (!node.IsCreated)
                    {
                        return true;
                    }
                    walk.PushChildren(context, node, revisit: false);
                }
            }
            finally
            {
                SubtreeWalk.Return(walk);
            }

            return false;
        }

        /// <summary>
        /// Recursively calls OnBeforeCreate for the node and its children.
        /// </summary>
        private void CallOnBeforeCreate(
            ISystemContext context,
            bool force,
            CancellationToken ct)
        {
            var walk = SubtreeWalk.Rent();
            try
            {
                walk.Push(this);
                while (walk.TryPop(out NodeState node, out _))
                {
                    ct.ThrowIfCancellationRequested();

                    if (force || !node.IsCreated)
                    {
                        node.OnBeforeCreate(context, node);
                    }

                    walk.PushChildren(context, node, revisit: false);
                }
            }
            finally
            {
                SubtreeWalk.Return(walk);
            }
        }

        /// <summary>
        /// Recursively calls OnBeforeAssignNodeIds for the node and its children.
        /// </summary>
        private void CallOnBeforeAssignNodeIds(
            ISystemContext context,
            List<BaseInstanceState> children)
        {
            OnBeforeAssignNodeIds(context);

            var walk = SubtreeWalk.Rent();
            try
            {
                walk.PushChildren(this, children, revisit: false);
                while (walk.TryPop(out NodeState node, out _))
                {
                    node.OnBeforeAssignNodeIds(context);
                    walk.PushChildren(context, node, revisit: false);
                }
            }
            finally
            {
                SubtreeWalk.Return(walk);
            }
        }

        /// <summary>
        /// Recursively calls OnAfterCreate for the node and its children.
        /// </summary>
        private void CallOnAfterCreate(
            ISystemContext context,
            List<BaseInstanceState>? children,
            bool force,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var walk = SubtreeWalk.Rent();
            try
            {
                if (children == null)
                {
                    walk.PushChildren(context, this, revisit: false);
                }
                else
                {
                    walk.PushChildren(this, children, revisit: false);
                }
                while (walk.TryPop(out NodeState node, out bool childrenVisited))
                {
                    if (!childrenVisited)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (walk.PushChildren(context, node, revisit: true))
                        {
                            continue;
                        }
                    }
                    node.CompleteCreate(context, force, ct);
                }
            }
            finally
            {
                SubtreeWalk.Return(walk);
            }

            CompleteCreate(context, force, ct);
        }

        /// <summary>
        /// Calls OnAfterCreate for this node only and marks it as created.
        /// </summary>
        private void CompleteCreate(ISystemContext context, bool force, CancellationToken ct)
        {
            if (force || !IsCreated)
            {
                OnAfterCreate(context, this, ct);
                IsCreated = true;
            }
        }

        /// <summary>
        /// Create an instance by copying another node.
        /// </summary>
        public virtual void Create(ISystemContext context, NodeState source)
        {
            Initialize(context, source);
            CallOnBeforeCreate(context, true, default);
            CreateInternal(context, false, true, default);
        }

        /// <summary>
        /// Updates serialized state from another node without invoking the creation lifecycle.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="context"/> compares equal to <see langword="null"/>;
        /// <paramref name="source"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal void UpdateFrom(ISystemContext context, NodeState source)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            Initialize(context, source);
        }

        /// <summary>
        /// Deletes an instance and its children (calls OnStateChange callback for each node).
        /// </summary>
        public virtual void Delete(ISystemContext context)
        {
            OnBeforeDelete(context);

            var walk = SubtreeWalk.Rent();
            try
            {
                walk.PushChildren(context, this, revisit: false);
                while (walk.TryPop(out NodeState node, out bool childrenVisited))
                {
                    if (!childrenVisited)
                    {
                        if (IsOverridden((Action<ISystemContext>)node.Delete))
                        {
                            // the override decides what happens to the node and its children.
                            node.Delete(context);
                            continue;
                        }
                        node.OnBeforeDelete(context);
                        if (walk.PushChildren(context, node, revisit: true))
                        {
                            continue;
                        }
                    }
                    node.CompleteDelete(context);
                }
            }
            finally
            {
                SubtreeWalk.Return(walk);
            }

            CompleteDelete(context);
        }

        /// <summary>
        /// Reports the deletion of this node only, after its children were deleted.
        /// </summary>
        private void CompleteDelete(ISystemContext context)
        {
            OnAfterDelete(context);

            IsCreated = false;
            m_initializedFromSource = false;
            ChangeMasks = NodeStateChangeMasks.Deleted;
            ClearChangeMasks(context, false);
        }

        /// <summary>
        /// Completes the create lifecycle for a predefined node and any
        /// children which have not already completed it.
        /// </summary>
        public void CreateAsPredefinedNode(ISystemContext context)
        {
            CreateAsPredefinedNode(context, default);
        }

        /// <summary>
        /// Completes the create lifecycle for a predefined node and any
        /// children which have not already completed it.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="ct">The cancellation token.</param>
        public void CreateAsPredefinedNode(
            ISystemContext context,
            CancellationToken ct)
        {
            CallOnBeforeCreate(context, false, ct);
            CreateInternal(context, false, false, ct);
        }

        /// <summary>
        /// Recursively assigns NodeIds to the node and its children.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="mappingTable">A table mapping the old node ids to the new node ids.</param>
        public virtual void AssignNodeIds(
            ISystemContext context,
            Dictionary<NodeId, NodeId> mappingTable)
        {
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);
            AssignNodeIds(context, children, mappingTable);
        }

        /// <summary>
        /// Recursively assigns NodeIds to the node and its children.
        /// </summary>
        private void AssignNodeIds(
            ISystemContext context,
            List<BaseInstanceState> children,
            Dictionary<NodeId, NodeId> mappingTable)
        {
            if (context.NodeIdFactory == null)
            {
                return;
            }

            // update id for instance.
            NodeId oldId = NodeId;
            NodeId newId = context.NodeIdFactory.New(context, this);

            if (!oldId.IsNull)
            {
                mappingTable[oldId] = newId;
            }

            NodeId = newId;

            // update id for children.
            for (int ii = 0; ii < children.Count; ii++)
            {
                children[ii].AssignNodeIds(context, mappingTable);
            }
        }

        /// <summary>
        /// Verifies that the node represents a valid node.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <returns>True if the node is currently valid.</returns>
        public virtual bool Validate(ISystemContext context)
        {
            NodeStateValidateHandler? onValidate = OnValidate;

            if (onValidate != null)
            {
                return onValidate(context, this);
            }

            return true;
        }

        /// <summary>
        /// Creates a browser for the entity references.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="view">The view to use.</param>
        /// <param name="referenceType">The reference type filter to use.</param>
        /// <param name="includeSubtypes">Whether to include sub-types.</param>
        /// <param name="browseDirection">The direction to browse.</param>
        /// <param name="browseName">The browse name of the targets to return.</param>
        /// <param name="additionalReferences">Any additional references that should be included in the list.</param>
        /// <param name="internalOnly">Only return references that are stored in memory.</param>
        /// <returns>A browser which enumerates the references for an entity.</returns>
        /// <remarks>
        /// <para>
        /// The node guards the browser build itself, so callers must not take a lock on the
        /// node. Browser construction on a node is serialized: two concurrent calls do not
        /// interleave their <see cref="PopulateBrowser"/> and <see cref="OnPopulateBrowser"/>
        /// work, which is what a handler that mutates the node during population relies on.
        /// </para>
        /// <para>
        /// The browser is a point-in-time copy - changes made to the node afterwards do not
        /// appear in it. It is <b>not</b> an atomic snapshot across the node's children,
        /// notifiers and references: writers take those collections' own locks and not the
        /// browse lock, so a browser built while a writer is running can pair children from
        /// before a change with references from after it. Each individual collection is read
        /// consistently; the combination is not a transaction.
        /// </para>
        /// <para>
        /// The returned browser is single-consumer: the caller owns it and must not share it
        /// with another thread. See <see cref="NodeBrowser"/>.
        /// </para>
        /// </remarks>
        public virtual INodeBrowser CreateBrowser(
            ISystemContext context,
            ViewDescription? view,
            NodeId referenceType,
            bool includeSubtypes,
            BrowseDirection browseDirection,
            QualifiedName browseName,
            IEnumerable<IReference>? additionalReferences,
            bool internalOnly)
        {
            bool guarded = context is INodeStateSnapshotBrowserGuard { RequiresSnapshotSafeBrowser: true };
            NodeStateCreateBrowserEventHandler? createBrowser = OnCreateBrowser;
            NodeStatePopulateBrowserEventHandler? populateBrowser = guarded ? OnPopulateBrowser : null;
            if (guarded && (createBrowser is not null || populateBrowser is not null))
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported);
            }

            NodeBrowser? browser = createBrowser?.Invoke(
                context,
                this,
                view,
                referenceType,
                includeSubtypes,
                browseDirection,
                browseName,
                additionalReferences,
                internalOnly);

            NodeBrowser? newBrowser = null;
            try
            {
                if (browser == null)
                {
                    newBrowser = CreateDefaultNodeBrowser(
                        context,
                        view,
                        referenceType,
                        includeSubtypes,
                        browseDirection,
                        browseName,
                        additionalReferences,
                        internalOnly);
                    browser = newBrowser;
                }

                lock (GetOrCreateBrowseLock())
                {
                    PopulateBrowser(context, browser);

                    (guarded ? populateBrowser : OnPopulateBrowser)?.Invoke(context, this, browser);
                }

                newBrowser = null;
                return browser;
            }
            finally
            {
                newBrowser?.Dispose();
            }
        }

        /// <summary>
        /// Populates the browser while holding the node's browse lock.
        /// </summary>
        /// <remarks>
        /// An override of <see cref="CreateBrowser"/> that builds its own browser instead of
        /// delegating to the base implementation must fill it through this method rather than
        /// calling <see cref="PopulateBrowser"/> directly. Calling <see cref="PopulateBrowser"/>
        /// straight leaves browser construction unserialized against other browses of the same
        /// node and skips <see cref="OnPopulateBrowser"/> altogether.
        /// </remarks>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="browser">The browser to populate.</param>
        /// <exception cref="ArgumentNullException"></exception>
        protected void PopulateBrowserSynchronized(ISystemContext context, NodeBrowser browser)
        {
            if (browser == null)
            {
                throw new ArgumentNullException(nameof(browser));
            }

            lock (GetOrCreateBrowseLock())
            {
                bool guarded = context is INodeStateSnapshotBrowserGuard { RequiresSnapshotSafeBrowser: true };
                NodeStatePopulateBrowserEventHandler? populateBrowser = guarded ? OnPopulateBrowser : null;
                if (guarded && populateBrowser is not null)
                {
                    throw new ServiceResultException(StatusCodes.BadNotSupported);
                }

                PopulateBrowser(context, browser);

                (guarded ? populateBrowser : OnPopulateBrowser)?.Invoke(context, this, browser);
            }
        }

        /// <summary>
        /// Creates a default NodeBrowser instance.
        /// </summary>
        private static NodeBrowser CreateDefaultNodeBrowser(
            ISystemContext context,
            ViewDescription? view,
            NodeId referenceType,
            bool includeSubtypes,
            BrowseDirection browseDirection,
            QualifiedName browseName,
            IEnumerable<IReference>? additionalReferences,
            bool internalOnly)
        {
            return new NodeBrowser(
                context,
                view,
                referenceType,
                includeSubtypes,
                browseDirection,
                browseName,
                additionalReferences,
                internalOnly);
        }

        /// <summary>
        /// Populates a table with all nodes in the hierarchy.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="browsePath">The path to the parent object.</param>
        /// <param name="hierarchy">A table of all nodes in the hierarchy.</param>
        /// <remarks>
        /// This method is use get a snapshot of the relative paths to all nodes in the hierarchy.
        /// The hierarchy may not be complete if portions of it are stored external systems.
        /// </remarks>
        public void GetInstanceHierarchy(
            ISystemContext context,
            string browsePath,
            Dictionary<NodeId, string> hierarchy)
        {
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                BaseInstanceState child = children[ii];
                string childPath = CoreUtils.Format("{0}/{1}", browsePath, child.SymbolicName);
                hierarchy[child.NodeId] = childPath;
                child.GetInstanceHierarchy(context, childPath, hierarchy);
            }
        }

        /// <summary>
        /// Populates a table with all references in the hierarchy.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="browsePath">The path to the parent object.</param>
        /// <param name="hierarchy">A table of all nodes in the hierarchy.</param>
        /// <param name="references">The references in the hierarchy.</param>
        /// <remarks>
        /// The method is used to serialize any additional references between nodes in the hierarchy.
        /// The references are stored as relative paths from the root node.
        /// Any references to nodes outside the hierachy are stored as NodeIds instead of relative paths.
        /// </remarks>
        public void GetHierarchyReferences(
            ISystemContext context,
            string browsePath,
            Dictionary<NodeId, string> hierarchy,
            List<NodeStateHierarchyReference> references)
        {
            lock (m_referencesLock)
            {
                // index any references.
                if (m_references is { } table)
                {
                    foreach (IReference reference in table.Keys)
                    {
                        var targetId = ExpandedNodeId.ToNodeId(
                            reference.TargetId,
                            context.NamespaceUris);

                        if (targetId.IsNull)
                        {
                            references.Add(new NodeStateHierarchyReference(browsePath, reference));
                            continue;
                        }

                        if (!hierarchy.TryGetValue(targetId, out string? targetPath))
                        {
                            references.Add(new NodeStateHierarchyReference(browsePath, reference));
                            continue;
                        }

                        references.Add(
                            new NodeStateHierarchyReference(browsePath, targetPath, reference));
                    }
                }
            }

            // recursive index the references for the children.
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                string childPath = CoreUtils.Format("{0}/{1}", browsePath, children[ii].SymbolicName);
                children[ii].GetHierarchyReferences(context, childPath, hierarchy, references);
            }
        }

        /// <summary>
        /// Recursively updates the targets of references.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="mappingTable">A table mapping the old node ids to the new node ids.</param>
        public virtual void UpdateReferenceTargets(
            ISystemContext context,
            Dictionary<NodeId, NodeId> mappingTable)
        {
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);
            UpdateReferenceTargets(context, children, mappingTable);
        }

        /// <summary>
        /// Recursively updates the targets of references.
        /// </summary>
        private void UpdateReferenceTargets(
            ISystemContext context,
            List<BaseInstanceState> children,
            Dictionary<NodeId, NodeId> mappingTable)
        {
            lock (m_referencesLock)
            {
                EnsureReferencesMutable();
                // check if there are references to update.
                if (m_references is { } table)
                {
                    var referencesToAdd = new List<IReference>();
                    var referencesToRemove = new List<IReference>();

                    foreach (IReference reference in table.Keys)
                    {
                        // check for absolute id.
                        var oldId = ExpandedNodeId.ToNodeId(
                            reference.TargetId,
                            context.NamespaceUris);

                        if (oldId.IsNull)
                        {
                            continue;
                        }

                        // look up new node id.
                        if (mappingTable.TryGetValue(oldId, out NodeId newId))
                        {
                            referencesToRemove.Add(reference);
                            referencesToAdd.Add(
                                new NodeStateReference(
                                    reference.ReferenceTypeId,
                                    reference.IsInverse,
                                    newId));
                        }
                    }

                    if (referencesToRemove.Count != 0)
                    {
                        m_referenceRevision++;
                    }

                    // remove old references.
                    for (int ii = 0; ii < referencesToRemove.Count; ii++)
                    {
                        if (table.Remove(referencesToRemove[ii]))
                        {
                            m_changeMasks |= NodeStateChangeMasks.References;
                        }
                    }

                    // add new references.
                    for (int ii = 0; ii < referencesToAdd.Count; ii++)
                    {
                        table[referencesToAdd[ii]] = null;
                        m_changeMasks |= NodeStateChangeMasks.References;
                    }
                }
            }

            // recursively update targets for children.
            for (int ii = 0; ii < children.Count; ii++)
            {
                children[ii].UpdateReferenceTargets(context, mappingTable);
            }
        }

        /// <summary>
        /// Populates the browser with references that meet the criteria.
        /// </summary>
        /// <remarks>
        /// Called by <see cref="PopulateBrowserSynchronized"/> while the node's browse lock is
        /// held, so it does not run concurrently with another browse of the same node. Keep an
        /// override to in-memory work: the lock is held for its duration, so blocking on I/O
        /// here stalls every other browse of this node. A browser that needs to reach an
        /// underlying system should defer that work to its own <see cref="INodeBrowser.Next"/>,
        /// as <c>DirectoryBrowser</c> does.
        /// </remarks>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="browser">The browser to populate.</param>
        protected virtual void PopulateBrowser(ISystemContext context, NodeBrowser browser)
        {
            // get the reference type being browsed.
            NodeId referenceTypeId = browser.ReferenceType;

            if (referenceTypeId.IsNull ||
                browser.ReferenceType == ReferenceTypeIds.References)
            {
                referenceTypeId = default;
            }

            List<BaseInstanceState> children = RentChildrenList();

            bool childrenRequired = referenceTypeId.IsNull;

            // check if any hierarchial reference is being requested.
            if (!childrenRequired &&
                context.TypeTable != null &&
                context.TypeTable
                    .IsTypeOf(browser.ReferenceType, ReferenceTypeIds.HierarchicalReferences) &&
                browser.BrowseDirection != BrowseDirection.Inverse)
            {
                childrenRequired = true;
            }

            // HasCondition is not hierarchical, but a node can have its alarms as children.
            if (!childrenRequired &&
                browser.BrowseDirection != BrowseDirection.Inverse &&
                (browser.ReferenceType == ReferenceTypeIds.HasCondition ||
                    (browser.IncludeSubtypes &&
                        browser.ReferenceType == ReferenceTypeIds.NonHierarchicalReferences) ||
                    context.TypeTable?.IsTypeOf(browser.ReferenceType, ReferenceTypeIds.HasCondition) == true))
            {
                childrenRequired = true;
            }

            // fetch the children but still need to filter by reference type.
            if (childrenRequired)
            {
                GetChildren(context, children);
                // reserve room when most children match; a filter usually leaves few of them.
                if (browser.BrowseName.IsNull &&
                    (referenceTypeId.IsNull || referenceTypeId == ReferenceTypeIds.HierarchicalReferences))
                {
                    browser.ReserveCapacity(
                        Math.Min(children.Count + kReservedReferences, kMaxReservedReferences));
                }
            }

            // add children.
            for (int ii = 0; ii < children.Count; ii++)
            {
                BaseInstanceState instance = children[ii];

                if (!browser.IsRequired(instance))
                {
                    continue;
                }

                if (browser.IsRequired(instance.ReferenceTypeId, false))
                {
                    browser.Add(instance.ReferenceTypeId, false, instance);
                }
            }

            ReturnChildrenList(children);

            List<Notifier>? notifiers = null;
            Lock? nl = Volatile.Read(ref m_notifiersLock);
            if (nl != null)
            {
                lock (nl)
                {
                    notifiers = m_notifiers != null ? [.. m_notifiers] : null;
                }
            }

            // add any notifiers.
            if (notifiers != null)
            {
                for (int ii = 0; ii < notifiers.Count; ii++)
                {
                    Notifier entry = notifiers[ii];
                    NodeState? node = entry.Node;

                    if (browser.IsRequired(entry.ReferenceTypeId, entry.IsInverse) && node != null)
                    {
                        browser.Add(entry.ReferenceTypeId, entry.IsInverse, node);
                    }
                }
            }

            var referencesToAdd = new List<IReference>();

            BrowseDirection browserBrowseDirection = browser.BrowseDirection;
            bool browserIncludeSubtypes = browser.IncludeSubtypes;
            NodeId browserReferenceType = browser.ReferenceType;

            lock (m_referencesLock)
            {
                // add any arbitrary references.
                if (context is INodeStateReferenceView view &&
                    view.TryGetReferences(this, out ArrayOf<IReference> capturedReferences))
                {
                    foreach (IReference reference in capturedReferences)
                    {
                        if (referenceTypeId.IsNull
                            ? (reference.IsInverse
                                ? browserBrowseDirection != BrowseDirection.Forward
                                : browserBrowseDirection != BrowseDirection.Inverse)
                            : browser.IsRequired(reference.ReferenceTypeId, reference.IsInverse))
                        {
                            referencesToAdd.Add(reference);
                        }
                    }
                }
                else if (m_references is { } table)
                {
                    if (referenceTypeId.IsNull)
                    {
                        foreach (IReference reference in table.Keys)
                        {
                            if (reference.IsInverse)
                            {
                                if (browserBrowseDirection == BrowseDirection.Forward)
                                {
                                    continue;
                                }
                            }
                            else if (browserBrowseDirection == BrowseDirection.Inverse)
                            {
                                continue;
                            }

                            referencesToAdd.Add(reference);
                        }
                    }
                    else
                    {
                        IList<IReference> references;
                        if (browserBrowseDirection != BrowseDirection.Inverse)
                        {
                            if (browserIncludeSubtypes)
                            {
                                references = table.Find(
                                    browserReferenceType,
                                    false,
                                    context.TypeTable);
                            }
                            else
                            {
                                references = table.Find(browserReferenceType, false);
                            }

                            for (int ii = 0; ii < references.Count; ii++)
                            {
                                referencesToAdd.Add(references[ii]);
                            }
                        }

                        if (browserBrowseDirection != BrowseDirection.Forward)
                        {
                            if (browserIncludeSubtypes)
                            {
                                references = table.Find(
                                    browserReferenceType,
                                    true,
                                    context.TypeTable);
                            }
                            else
                            {
                                references = table.Find(browserReferenceType, true);
                            }

                            for (int ii = 0; ii < references.Count; ii++)
                            {
                                referencesToAdd.Add(references[ii]);
                            }
                        }
                    }
                }
            }

            foreach (IReference reference in referencesToAdd)
            {
                browser.Add(reference);
            }
        }

        /// <summary>
        /// Room reserved in a browser for the references that are not children, such as the type
        /// definition and the parent.
        /// </summary>
        private const int kReservedReferences = 4;

        /// <summary>
        /// The most references a browser gets room for before they are known to be returned.
        /// </summary>
        private const int kMaxReservedReferences = 64;

        /// <summary>
        /// Takes the thread's empty list for <see cref="GetChildren"/>, or a new one when an
        /// outer operation on this thread uses it. The caller owns it until it gives it back with
        /// <see cref="ReturnChildrenList"/>, or drops it when it throws.
        /// </summary>
        private static List<BaseInstanceState> RentChildrenList()
        {
            List<BaseInstanceState> children = t_children ?? [];
            t_children = null;
            return children;
        }

        /// <summary>
        /// Clears a list of <see cref="RentChildrenList"/> and keeps it for the thread, unless it
        /// grew too large.
        /// </summary>
        private static void ReturnChildrenList(List<BaseInstanceState> children)
        {
            if (children.Capacity <= kMaxRetainedChildren)
            {
                children.Clear();
                t_children = children;
            }
        }

        /// <summary>
        /// The largest list of children a thread keeps for its next operation.
        /// </summary>
        private const int kMaxRetainedChildren = 256;

        /// <summary>
        /// The empty children list of the thread, or <c>null</c> while an operation uses it.
        /// </summary>
        [ThreadStatic]
        private static List<BaseInstanceState>? t_children;

        /// <summary>
        /// Reads the values for a set of attributes.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeIds">The attributes to read.</param>
        /// <returns>
        /// A list of values.
        /// If any error occurs for an attribute the value will be null.
        /// </returns>
        public virtual ArrayOf<Variant> ReadAttributes(
            ISystemContext context,
            params uint[] attributeIds)
        {
            if (attributeIds == null)
            {
                return [];
            }

            // filled in place and wrapped without a copy; a list would be copied again.
            var values = new Variant[attributeIds.Length];
            var scratch = new DataValue();

            for (int ii = 0; ii < attributeIds.Length; ii++)
            {
                // Reset the reusable DataValue so ReadNonValueAttribute sees Variant.Null
                // as the initial valueToRead (required for !value.IsNull guard logic).
                scratch = scratch.WithWrappedValue(Variant.Null);

                ServiceResult result = ReadAttribute(
                    context,
                    attributeIds[ii],
                    default,
                    default,
                    ref scratch);

                values[ii] = ServiceResult.IsBad(result) ? default : scratch.WrappedValue;
            }

            return values;
        }

        /// <summary>
        /// Reads the values for a set of attributes.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="values">The array to store the values.</param>
        /// <param name="attributeIds">The attributes to read.</param>
        /// <exception cref="ArgumentException"></exception>
        public virtual void ReadAttributes(
            ISystemContext context,
            ref Variant[] values,
            params uint[] attributeIds)
        {
            if (attributeIds == null)
            {
                return;
            }

            if (values?.Length != attributeIds.Length)
            {
                throw new ArgumentException("Values array must be the same length as the attributeIds array.");
            }

            DateTimeUtc sourceTimeStamp = DateTimeUtc.MinValue;

            for (int ii = 0; ii < attributeIds.Length; ii++)
            {
                values[ii] = Variant.Null;
                ReadAttribute(
                    context,
                    attributeIds[ii],
                    ref values[ii],
                    ref sourceTimeStamp);
            }
        }

        /// <summary>
        /// Reads the value of an attribute.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="value">The value.</param>
        /// <param name="sourceTimestamp">The source timestamp.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <returns>
        /// </returns>
        /// <remarks>
        /// Runs the node middleware around the read, like <see cref="ReadAttributeAsync"/>.
        /// </remarks>
        public virtual ServiceResult ReadAttribute(
            ISystemContext context,
            uint attributeId,
            ref Variant value,
            ref DateTimeUtc sourceTimestamp,
            NumericRange indexRange = default,
            QualifiedName dataEncoding = default)
        {
            AttributeMiddleware[]? middleware = Volatile.Read(ref m_middleware);
            if (middleware == null)
            {
                return ReadAttributeWithoutMiddleware(
                    context, attributeId, ref value, ref sourceTimestamp, indexRange, dataEncoding);
            }

            var access = new AttributeAccess(
                new NodeCallbackContext(context, CancellationToken.None),
                this,
                attributeId,
                indexRange,
                dataEncoding);
            ServiceResult result;
            try
            {
                result = AttributeMiddlewarePipeline.OnReading(middleware, access) ??
                    ReadAttributeWithoutMiddleware(
                        context, attributeId, ref value, ref sourceTimestamp, indexRange, dataEncoding);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = ServiceResult.Create(e, StatusCodes.BadUnexpectedError, "Failed to read attribute.");
            }
            result ??= ServiceResult.Good;
            if (ServiceResult.IsBad(result))
            {
                value = Variant.Null;
            }
            var read = new DataValue(
                value,
                ServiceResult.IsBad(result) ? result.StatusCode : StatusCodes.Good,
                sourceTimestamp,
                DateTimeUtc.MinValue);
            AttributeMiddlewarePipeline.OnRead(middleware, access, ref read, ref result);
            value = read.WrappedValue;
            sourceTimestamp = read.SourceTimestamp;
            return result;
        }

        private ServiceResult ReadAttributeWithoutMiddleware(
            ISystemContext context,
            uint attributeId,
            ref Variant value,
            ref DateTimeUtc sourceTimestamp,
            NumericRange indexRange,
            QualifiedName dataEncoding)
        {
            ServiceResult serviceResult;

            // read value attribute.
            if (attributeId == Attributes.Value)
            {
                try
                {
                    serviceResult = ReadValueAttribute(
                        context,
                        indexRange,
                        dataEncoding,
                        ref value,
                        ref sourceTimestamp);
                }
                catch (Exception e)
                {
                    serviceResult = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Failed to read value attribute from node.");
                }
            }
            // read any non-value attribute.
            else
            {
                try
                {
                    serviceResult = ReadNonValueAttribute(context, attributeId, ref value);
                }
                catch (Exception e)
                {
                    serviceResult = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Failed to read non value attribute from node.");
                }
            }

            // update value.
            if (ServiceResult.IsBad(serviceResult))
            {
                value = Variant.Null;
            }

            return serviceResult;
        }

        /// <summary>
        /// Reads the value of an attribute.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <param name="value">The value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        public virtual ServiceResult ReadAttribute(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref DataValue value)
        {
            return ReadAttributeCore(
                context, attributeId, indexRange, dataEncoding, ref value);
        }

        /// <summary>
        /// Reads an attribute.
        /// </summary>
        /// <remarks>
        /// Deliberately takes no node-wide lock. Reading an attribute dispatches to
        /// caller-supplied handlers (<c>OnReadValue</c> and its siblings), and a handler may
        /// take locks of its own. Holding a lock on the node across one puts the node into
        /// an unknown lock order and deadlocks against any caller that takes that lock first
        /// and then touches the node. The asynchronous read path has always snapshotted
        /// under a lock and released before dispatching; this matches it. The individual
        /// attribute fields guard themselves.
        /// </remarks>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <param name="value">The value.</param>
        private ServiceResult ReadAttributeCore(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref DataValue value)
        {
            Variant valueToRead = value.WrappedValue;

            _ = ServiceResult.Good;
            DateTimeUtc sourceTimestamp = value.SourceTimestamp;
            ushort sourcePicoseconds = value.SourcePicoseconds;

            ServiceResult result;
            // read value attribute.
            if (attributeId == Attributes.Value)
            {
                try
                {
                    result = ReadValueAttribute(
                        context,
                        indexRange,
                        dataEncoding,
                        ref valueToRead,
                        ref sourceTimestamp);

                    sourcePicoseconds = 0;
                }
                catch (Exception e)
                {
                    result = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Failed to read value attribute from node.");
                }
            }
            // read any non-value attribute.
            else
            {
                try
                {
                    result = ReadNonValueAttribute(context, attributeId, ref valueToRead);
                }
                catch (Exception e)
                {
                    result = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Failed to read non value attribute from node.");
                }
            }

            // Compute final status and value in one rebind to avoid
            // intermediate With-chain allocations.
            StatusCode finalStatus = result != null && result != ServiceResult.Good
                ? result.StatusCode
                : StatusCodes.Good;
            Variant finalValue = StatusCode.IsBad(finalStatus) ? Variant.Null : valueToRead;

            value = new DataValue(
                finalValue,
                finalStatus,
                sourceTimestamp,
                value.ServerTimestamp,
                sourcePicoseconds,
                value.ServerPicoseconds);

            // return result.
            return result!;
        }

        /// <summary>
        /// Asynchronous sibling of
        /// <see cref="ReadAttribute(ISystemContext, uint, NumericRange, QualifiedName, ref DataValue)"/>.
        /// The default implementation simply wraps the synchronous call
        /// so behaviour is bit-identical for
        /// every <see cref="NodeState"/> that does not override it. Derived
        /// types (notably <see cref="BaseVariableState"/>) can override
        /// this method to dispatch to true asynchronous read hooks without
        /// blocking a thread.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <param name="seed">Seed DataValue carrying any pre-populated fields
        /// (e.g. ServerTimestamp). The async return tuple carries the
        /// populated result.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>
        /// A tuple of <see cref="ServiceResult"/> and <see cref="DataValue"/>:
        /// the service result conveys status / diagnostic info, the data value
        /// carries the populated attribute value.
        /// </returns>
        public ValueTask<(ServiceResult Result, DataValue Value)> ReadAttributeAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            DataValue seed,
            CancellationToken cancellationToken = default)
        {
            AttributeMiddleware[]? middleware = Volatile.Read(ref m_middleware);
            if (middleware != null)
            {
                return ReadAttributeWithMiddlewareAsync(
                    middleware, context, attributeId, indexRange, dataEncoding, seed, cancellationToken);
            }
            return ReadAttributeCoreAsync(context, attributeId, indexRange, dataEncoding, seed, cancellationToken);
        }

        /// <summary>
        /// Reads an attribute through the node middleware.
        /// </summary>
        private async ValueTask<(ServiceResult Result, DataValue Value)> ReadAttributeWithMiddlewareAsync(
            AttributeMiddleware[] middleware,
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            DataValue seed,
            CancellationToken cancellationToken)
        {
            var access = new AttributeAccess(
                new NodeCallbackContext(context, cancellationToken),
                this,
                attributeId,
                indexRange,
                dataEncoding);
            ServiceResult result;
            DataValue value;
            try
            {
                ServiceResult? denied = AttributeMiddlewarePipeline.OnReading(middleware, access);
                if (denied != null)
                {
                    result = denied;
                    value = seed.WithWrappedValue(Variant.Null).WithStatus(denied.StatusCode);
                }
                else
                {
                    (result, value) = await ReadAttributeCoreAsync(
                        context, attributeId, indexRange, dataEncoding, seed, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = ServiceResult.Create(e, StatusCodes.BadUnexpectedError, "Failed to read attribute.");
                value = seed.WithWrappedValue(Variant.Null).WithStatus(result.StatusCode);
            }
            result ??= ServiceResult.Good;
            AttributeMiddlewarePipeline.OnRead(middleware, access, ref value, ref result);
            return (result, value);
        }

        /// <summary>
        /// Reads an attribute without the node middleware. The default implementation runs
        /// the synchronous read; <see cref="BaseVariableState"/> resolves its
        /// <see cref="BaseVariableState.ValueSource"/> asynchronously.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <param name="seed">Seed DataValue carrying any pre-populated fields.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        protected virtual ValueTask<(ServiceResult Result, DataValue Value)> ReadAttributeCoreAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            DataValue seed,
            CancellationToken cancellationToken = default)
        {
            ServiceResult result;
            DataValue value = seed;
            result = ReadAttribute(context, attributeId, indexRange, dataEncoding, ref value);
            return new ValueTask<(ServiceResult, DataValue)>((result, value));
        }

        /// <summary>
        /// Adds a middleware to the attribute pipeline of this node. It runs on
        /// <see cref="ReadAttributeAsync"/> and <see cref="WriteAttributeAsync"/>, for
        /// every attribute, after the middleware added before it.
        /// </summary>
        /// <param name="middleware">The middleware.</param>
        /// <exception cref="ArgumentNullException"><paramref name="middleware"/> is <c>null</c>.</exception>
        public void UseMiddleware(AttributeMiddleware middleware)
        {
            if (middleware == null)
            {
                throw new ArgumentNullException(nameof(middleware));
            }
            AttributeMiddleware[]? current;
            do
            {
                current = Volatile.Read(ref m_middleware);
            }
            while (Interlocked.CompareExchange(
                ref m_middleware,
                AttributeMiddlewarePipeline.Append(current, middleware),
                current) != current);
        }

        /// <summary>
        /// Removes a middleware from the attribute pipeline of this node.
        /// </summary>
        /// <param name="middleware">The middleware.</param>
        /// <returns><c>true</c> if the middleware was removed.</returns>
        public bool RemoveMiddleware(AttributeMiddleware middleware)
        {
            AttributeMiddleware[]? current;
            AttributeMiddleware[]? updated;
            do
            {
                current = Volatile.Read(ref m_middleware);
                if (current == null || Array.IndexOf(current, middleware) < 0)
                {
                    return false;
                }
                updated = current.Where(m => !ReferenceEquals(m, middleware)).ToArray();
                if (updated.Length == 0)
                {
                    updated = null;
                }
            }
            while (Interlocked.CompareExchange(ref m_middleware, updated, current) != current);
            return true;
        }

        /// <summary>
        /// The middleware of this node, in the order it runs.
        /// </summary>
        public IReadOnlyList<AttributeMiddleware> Middleware =>
            (IReadOnlyList<AttributeMiddleware>?)Volatile.Read(ref m_middleware) ?? [];

        /// <summary>
        /// Runs the read middleware of this node around a value the node did not read, such
        /// as a value its source reported: <c>OnReading</c> may reject it, and <c>OnRead</c>
        /// sees and may change the value, as for a read of the whole attribute.
        /// </summary>
        /// <param name="context">The context of the read.</param>
        /// <param name="attributeId">The attribute.</param>
        /// <param name="value">The value; replaced by what the middleware returns.</param>
        internal void ApplyReadMiddleware(ISystemContext context, uint attributeId, ref DataValue value)
        {
            AttributeMiddleware[]? middleware = Volatile.Read(ref m_middleware);
            if (middleware == null)
            {
                return;
            }

            var access = new AttributeAccess(
                new NodeCallbackContext(context, CancellationToken.None),
                this,
                attributeId,
                default,
                default);
            ServiceResult result;
            try
            {
                result = AttributeMiddlewarePipeline.OnReading(middleware, access) ?? ServiceResult.Good;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = ServiceResult.Create(e, StatusCodes.BadUnexpectedError, "Failed to read attribute.");
            }
            if (ServiceResult.IsBad(result))
            {
                value = DataValue.FromStatusCode(result.StatusCode);
            }
            AttributeMiddlewarePipeline.OnRead(middleware, access, ref value, ref result);
            if (ServiceResult.IsBad(result) && !StatusCode.IsBad(value.StatusCode))
            {
                value = DataValue.FromStatusCode(result.StatusCode);
            }
        }

        /// <summary>
        /// Reads the value for any non-value attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="attributeId">The attribute identifier <see cref="Attributes"/>.</param>
        /// <param name="value">The returned value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected virtual ServiceResult ReadNonValueAttribute(
            ISystemContext context,
            uint attributeId,
            ref Variant value)
        {
            ServiceResult result = ServiceResult.Good;

            switch (attributeId)
            {
                case Attributes.NodeId:
                    NodeId nodeId = m_nodeId;
                    NodeAttributeEventHandler<NodeId>? onReadNodeId = OnReadNodeId;
                    if (onReadNodeId != null)
                    {
                        result = onReadNodeId(context, this, ref nodeId);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    value = nodeId;
                    return result;
                case Attributes.NodeClass:
                    NodeClass nodeClass = NodeClass;
                    NodeAttributeEventHandler<NodeClass>? onReadNodeClass = OnReadNodeClass;
                    if (onReadNodeClass != null)
                    {
                        result = onReadNodeClass(context, this, ref nodeClass);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    value = Variant.From(nodeClass);
                    return result;
                case Attributes.BrowseName:
                    QualifiedName browseName = m_browseName;
                    NodeAttributeEventHandler<QualifiedName>? onReadBrowseName = OnReadBrowseName;
                    if (onReadBrowseName != null)
                    {
                        result = onReadBrowseName(context, this, ref browseName);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    value = browseName;
                    return result;
                case Attributes.DisplayName:
                    LocalizedText displayName = m_displayName;
                    NodeAttributeEventHandler<LocalizedText>? onReadDisplayName = OnReadDisplayName;
                    if (onReadDisplayName != null)
                    {
                        result = onReadDisplayName(context, this, ref displayName);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    value = displayName;
                    if (!value.IsNull || result != null)
                    {
                        return result;
                    }
                    break;
                case Attributes.Description:
                    LocalizedText description = m_description;
                    NodeAttributeEventHandler<LocalizedText>? onReadDescription = OnReadDescription;
                    if (onReadDescription != null)
                    {
                        result = onReadDescription(context, this, ref description);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    value = description;
                    if (!value.IsNull || result != null)
                    {
                        return result;
                    }
                    break;
                case Attributes.WriteMask:
                    AttributeWriteMask writeMask = m_writeMask;
                    NodeAttributeEventHandler<AttributeWriteMask>? onReadWriteMask = OnReadWriteMask;
                    if (onReadWriteMask != null)
                    {
                        result = onReadWriteMask(context, this, ref writeMask);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    value = (uint)writeMask;
                    return result;
                case Attributes.UserWriteMask:
                    AttributeWriteMask userWriteMask = m_userWriteMask;
                    NodeAttributeEventHandler<AttributeWriteMask>? onReadUserWriteMask
                        = OnReadUserWriteMask;
                    if (onReadUserWriteMask != null)
                    {
                        result = onReadUserWriteMask(context, this, ref userWriteMask);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    else if (userWriteMask == AttributeWriteMask.None)
                    {
                        // a UserWriteMask that is neither set nor computed per user is
                        // not configured, and writes then only check the WriteMask (see
                        // CheckUserWriteMask). Report the WriteMask so the attribute
                        // describes what the current user can actually write (Part 3
                        // 8.60: a clear bit means not writeable). A node cannot be made
                        // read-only for all users with a UserWriteMask of 0; clear the
                        // WriteMask or use OnReadUserWriteMask for that.
                        userWriteMask = m_writeMask;
                        NodeAttributeEventHandler<AttributeWriteMask>? onReadEffectiveWriteMask =
                            OnReadWriteMask;
                        if (onReadEffectiveWriteMask != null)
                        {
                            result = onReadEffectiveWriteMask(context, this, ref userWriteMask);
                            if (!ServiceResult.IsGood(result))
                            {
                                return result;
                            }
                        }
                    }
                    value = (uint)userWriteMask;
                    return result;
                case Attributes.RolePermissions:
                    ArrayOf<RolePermissionType> rolePermissions = RolePermissions;

                    NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? onReadRolePermissions =
                        OnReadRolePermissions;
                    if (onReadRolePermissions != null)
                    {
                        result = onReadRolePermissions(context, this, ref rolePermissions);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    if (!rolePermissions.IsNull)
                    {
                        value = Variant.FromStructure(rolePermissions);
                        return result;
                    }
                    // An optional attribute without a value, also after a read
                    // handler, is not supported by the node (Part 4, Read:
                    // Bad_AttributeIdInvalid); Good with a null value is invalid.
                    break;
                case Attributes.UserRolePermissions:
                    ArrayOf<RolePermissionType> userRolePermissions = UserRolePermissions;

                    NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? onReadUserRolePermissions =
                        OnReadUserRolePermissions;
                    if (onReadUserRolePermissions != null)
                    {
                        result = onReadUserRolePermissions(context, this, ref userRolePermissions);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    if (!userRolePermissions.IsNull)
                    {
                        value = Variant.FromStructure(userRolePermissions);
                        return result;
                    }
                    break;
                case Attributes.AccessRestrictions:
                    AccessRestrictionType? accessRestrictions = AccessRestrictions;
                    NodeAttributeEventHandler<AccessRestrictionType?>? onReadAccessRestrictions =
                        OnReadAccessRestrictions;
                    if (onReadAccessRestrictions != null)
                    {
                        result = onReadAccessRestrictions(context, this, ref accessRestrictions);
                        if (!ServiceResult.IsGood(result))
                        {
                            return result;
                        }
                    }
                    if (accessRestrictions.HasValue)
                    {
                        value = (ushort)accessRestrictions.GetValueOrDefault();
                        return result;
                    }
                    break;
            }

            return s_badAttributeIdInvalid;
        }

        /// <summary>
        /// The result of reading an attribute the node does not support.
        /// Shared because the permission checks of every service request
        /// read the optional security attributes of each node.
        /// </summary>
        private static readonly ServiceResult s_badAttributeIdInvalid =
            new(StatusCodes.BadAttributeIdInvalid);

        /// <summary>
        /// When overridden in a derived class, iReads the value for the value attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <param name="value">The value to be returned.</param>
        /// <param name="sourceTimestamp">The source timestamp.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected virtual ServiceResult ReadValueAttribute(
            ISystemContext context,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref Variant value,
            ref DateTimeUtc sourceTimestamp)
        {
            value = Variant.Null;
            sourceTimestamp = DateTimeUtc.MinValue;
            return StatusCodes.BadAttributeIdInvalid;
        }

        /// <summary>
        /// Writes the specified attribute value.
        /// </summary>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="value">The value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        /// <remarks>
        /// Runs the node middleware around the write, like <see cref="WriteAttributeAsync"/>.
        /// </remarks>
        public ServiceResult WriteAttribute(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value)
        {
            AttributeMiddleware[]? middleware = Volatile.Read(ref m_middleware);
            if (middleware == null)
            {
                return WriteAttributeWithoutMiddleware(context, attributeId, indexRange, value);
            }

            var access = new AttributeAccess(
                new NodeCallbackContext(context, CancellationToken.None),
                this,
                attributeId,
                indexRange,
                QualifiedName.Null);
            ServiceResult? result;
            try
            {
                result = AttributeMiddlewarePipeline.OnWriting(middleware, access, ref value) ??
                    WriteAttributeWithoutMiddleware(context, attributeId, indexRange, value);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = ServiceResult.Create(e, StatusCodes.BadUnexpectedError, "Failed to write attribute.");
            }
            result ??= ServiceResult.Good;
            AttributeMiddlewarePipeline.OnWritten(middleware, access, value, result);
            return result;
        }

        private ServiceResult WriteAttributeWithoutMiddleware(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value)
        {
            if (attributeId == Attributes.Value && m_writeOperationExecutor is { } executor)
            {
                return WriteValueThroughExecutor(executor, context, indexRange, value);
            }
            return WriteAttributeCore(context, attributeId, indexRange, value);
        }

        /// <summary>
        /// Runs a synchronous Value write through the bound executor. A separate method, so the
        /// closure over the arguments is only allocated when an executor is bound, not on every write.
        /// </summary>
        private ServiceResult WriteValueThroughExecutor(
            NodeWriteOperationExecutor executor,
            ISystemContext context,
            NumericRange indexRange,
            DataValue value)
        {
            return executor.ExecuteSynchronously(
                () => WriteAttributeCore(context, Attributes.Value, indexRange, value));
        }

        /// <summary>
        /// Writes an attribute.
        /// </summary>
        /// <remarks>
        /// The node does not take a node-wide lock around caller-supplied handlers because
        /// those handlers may take locks of their own. Individual attribute fields guard
        /// themselves. A runtime may bind an internal operation executor to coordinate a
        /// complete Value write without exposing its synchronization mechanism.
        /// </remarks>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="value">The value.</param>
        private ServiceResult WriteAttributeCore(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value)
        {
            Variant valueToWrite = value.WrappedValue;

            if (attributeId == Attributes.Value)
            {
                // writes to server timestamp never supported.
                if (value.ServerTimestamp != DateTimeUtc.MinValue)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadWriteNotSupported,
                        "Cannot write to server timestamp");
                }

                // the Value of a VariableType is guarded by the ValueForVariableType bit of the
                // UserWriteMask (Part 3 5.2.8); Variables use the UserAccessLevel instead.
                if (NodeClass == NodeClass.VariableType)
                {
                    ServiceResult? valueWriteMaskResult = CheckUserWriteMask(
                        context,
                        AttributeWriteMask.ValueForVariableType);

                    if (valueWriteMaskResult != null)
                    {
                        return valueWriteMaskResult;
                    }
                }

                // call implementation.
                try
                {
                    return WriteValueAttribute(
                        context,
                        indexRange,
                        valueToWrite,
                        value.StatusCode,
                        value.SourceTimestamp);
                }
                catch (Exception e)
                {
                    return ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Failed to write value attribute.");
                }
            }

            // writes to status code or timestamps never supported.
            if (!value.StatusCode.Equals(StatusCodes.Good, StatusCodeComparison.AllBits) ||
                value.ServerTimestamp != DateTimeUtc.MinValue ||
                value.SourceTimestamp != DateTimeUtc.MinValue)
            {
                return ServiceResult.Create(
                    StatusCodes.BadWriteNotSupported,
                    "Cannot write timestamps or status codes to non value attributes.");
            }

            // cannot use index range for non-value attributes.
            if (!indexRange.IsNull)
            {
                return ServiceResult.Create(
                    StatusCodes.BadIndexRangeInvalid,
                    "Index range can only be specified for value attribute");
            }

            // the UserWriteMask restricts which of the writable attributes the current user
            // may write (Part 3 5.2.8), mirroring the UserAccessLevel check of the value path.
            // Attributes the WriteMask does not allow are rejected by the handlers below.
            ServiceResult? userWriteMaskResult = CheckUserWriteMask(
                context,
                GetAttributeWriteMask(attributeId));

            if (userWriteMaskResult != null)
            {
                return userWriteMaskResult;
            }

            // call implementation.
            try
            {
                return WriteNonValueAttribute(context, attributeId, valueToWrite);
            }
            catch (Exception e)
            {
                return ServiceResult.Create(e,
                    StatusCodes.BadUnexpectedError,
                    "Failed to write non value attribute");
            }
        }

        /// <summary>
        /// Checks the <see cref="UserWriteMask"/> for an attribute the
        /// <see cref="WriteMask"/> allows to be written.
        /// </summary>
        /// <returns><c>null</c> if the write may proceed, otherwise the error.</returns>
        private ServiceResult? CheckUserWriteMask(
            ISystemContext context,
            AttributeWriteMask attributeMask)
        {
            if (attributeMask == AttributeWriteMask.None || (WriteMask & attributeMask) == 0)
            {
                return null;
            }

            AttributeWriteMask userWriteMask = UserWriteMask;
            NodeAttributeEventHandler<AttributeWriteMask>? onReadUserWriteMask =
                OnReadUserWriteMask;

            // a UserWriteMask that is neither set nor computed per user is treated as
            // not configured (nodes built in code and NodeSets frequently leave it 0);
            // a read of the attribute then reports the WriteMask, consistent with this.
            bool userWriteMaskConfigured = onReadUserWriteMask != null ||
                userWriteMask != AttributeWriteMask.None;

            if (onReadUserWriteMask != null)
            {
                // a failing handler fails only this attribute, like the read path.
                ServiceResult maskResult;

                try
                {
                    maskResult = onReadUserWriteMask(context, this, ref userWriteMask);
                }
                catch (Exception e)
                {
                    return ServiceResult.Create(e,
                        StatusCodes.BadUnexpectedError,
                        "Failed to read UserWriteMask.");
                }

                if (ServiceResult.IsBad(maskResult))
                {
                    return maskResult;
                }
            }

            if (userWriteMaskConfigured && (userWriteMask & attributeMask) == 0)
            {
                return StatusCodes.BadUserAccessDenied;
            }

            return null;
        }

        /// <summary>
        /// Returns the <see cref="AttributeWriteMask"/> bit that controls writing a
        /// non-value attribute, or <see cref="AttributeWriteMask.None"/> if there is none.
        /// </summary>
        private static AttributeWriteMask GetAttributeWriteMask(uint attributeId)
        {
            return attributeId switch
            {
                Attributes.NodeId => AttributeWriteMask.NodeId,
                Attributes.NodeClass => AttributeWriteMask.NodeClass,
                Attributes.BrowseName => AttributeWriteMask.BrowseName,
                Attributes.DisplayName => AttributeWriteMask.DisplayName,
                Attributes.Description => AttributeWriteMask.Description,
                Attributes.WriteMask => AttributeWriteMask.WriteMask,
                Attributes.UserWriteMask => AttributeWriteMask.UserWriteMask,
                Attributes.DataType => AttributeWriteMask.DataType,
                Attributes.ValueRank => AttributeWriteMask.ValueRank,
                Attributes.ArrayDimensions => AttributeWriteMask.ArrayDimensions,
                Attributes.IsAbstract => AttributeWriteMask.IsAbstract,
                Attributes.Symmetric => AttributeWriteMask.Symmetric,
                Attributes.InverseName => AttributeWriteMask.InverseName,
                Attributes.ContainsNoLoops => AttributeWriteMask.ContainsNoLoops,
                Attributes.EventNotifier => AttributeWriteMask.EventNotifier,
                Attributes.AccessLevel => AttributeWriteMask.AccessLevel,
                Attributes.UserAccessLevel => AttributeWriteMask.UserAccessLevel,
                Attributes.MinimumSamplingInterval => AttributeWriteMask.MinimumSamplingInterval,
                Attributes.Historizing => AttributeWriteMask.Historizing,
                Attributes.Executable => AttributeWriteMask.Executable,
                Attributes.UserExecutable => AttributeWriteMask.UserExecutable,
                Attributes.DataTypeDefinition => AttributeWriteMask.DataTypeDefinition,
                Attributes.RolePermissions => AttributeWriteMask.RolePermissions,
                Attributes.AccessRestrictions => AttributeWriteMask.AccessRestrictions,
                Attributes.AccessLevelEx => AttributeWriteMask.AccessLevelEx,
                _ => AttributeWriteMask.None
            };
        }

        /// <summary>
        /// Asynchronous sibling of
        /// <see cref="WriteAttribute(ISystemContext, uint, NumericRange, DataValue)"/>.
        /// Derived types customize Value writes through <see cref="WriteAttributeCoreAsync"/>.
        /// </summary>
        /// <remarks>
        /// This public entrypoint is non-virtual so it can admit a complete Value write before virtual core
        /// dispatch. Non-Value attributes dispatch to the core without Value-write admission.
        /// Derived implementations must override <see cref="WriteAttributeCoreAsync"/> instead.
        /// </remarks>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="value">The value to write.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public ValueTask<ServiceResult> WriteAttributeAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken = default)
        {
            AttributeMiddleware[]? middleware = Volatile.Read(ref m_middleware);
            if (middleware != null)
            {
                return WriteAttributeWithMiddlewareAsync(
                    middleware, context, attributeId, indexRange, value, cancellationToken);
            }

            return WriteAttributeAdmittedAsync(context, attributeId, indexRange, value, cancellationToken);
        }

        /// <summary>
        /// Writes an attribute through the node middleware.
        /// </summary>
        private async ValueTask<ServiceResult> WriteAttributeWithMiddlewareAsync(
            AttributeMiddleware[] middleware,
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken)
        {
            var access = new AttributeAccess(
                new NodeCallbackContext(context, cancellationToken),
                this,
                attributeId,
                indexRange,
                QualifiedName.Null);
            ServiceResult result;
            try
            {
                result = AttributeMiddlewarePipeline.OnWriting(middleware, access, ref value) ??
                    await WriteAttributeAdmittedAsync(
                        context, attributeId, indexRange, value, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = ServiceResult.Create(e, StatusCodes.BadUnexpectedError, "Failed to write attribute.");
            }
            AttributeMiddlewarePipeline.OnWritten(middleware, access, value, result ?? ServiceResult.Good);
            return result ?? ServiceResult.Good;
        }

        /// <summary>
        /// Admits a Value write through the bound executor, if any, and dispatches to the core.
        /// </summary>
        private ValueTask<ServiceResult> WriteAttributeAdmittedAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken)
        {
            if (attributeId != Attributes.Value)
            {
                return WriteAttributeCoreAsync(context, attributeId, indexRange, value, cancellationToken);
            }

            if (m_writeOperationExecutor is not { } executor)
            {
                return WriteAttributeCoreAsync(context, attributeId, indexRange, value, cancellationToken);
            }

            return WriteValueThroughExecutorAsync(executor, context, indexRange, value, cancellationToken);
        }

        /// <summary>
        /// Runs an asynchronous Value write through the bound executor. A separate method, so the
        /// closure over the arguments is only allocated when an executor is bound: the compiler
        /// creates the closure at the entry of the method whose parameters it captures, which
        /// would charge every unbound write for it.
        /// </summary>
        private ValueTask<ServiceResult> WriteValueThroughExecutorAsync(
            NodeWriteOperationExecutor executor,
            ISystemContext context,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken)
        {
            return executor.ExecuteAsynchronouslyAsync(
                ct => WriteAttributeCoreAsync(context, Attributes.Value, indexRange, value, ct),
                cancellationToken);
        }

        /// <summary>
        /// Runs the asynchronous Value-write core.
        /// </summary>
        /// <remarks>
        /// Derived implementations that need to retain native validation, callbacks, and cache commit must call
        /// this method with <see langword="base"/>. The public <see cref="WriteAttributeAsync"/> method admits
        /// a complete Value write before calling this virtual method. A Value-write core must not await another
        /// public Value write for the same node; that call waits behind the current admission until it is
        /// cancelled, while the outer write retains admission.
        /// The base implementation returns BadNotSupported for executor-bound Value writes without invoking
        /// synchronous validation, write handlers, or cache updates. Unbound Value writes and non-Value
        /// attributes retain the ordinary synchronous fallback.
        /// </remarks>
        /// <param name="context">The context for the current operation.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="indexRange">The elements to write, or a null range for the complete value.</param>
        /// <param name="value">The value, status, and timestamp to write.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>The validation, callback, and cache-commit result.</returns>
        protected virtual ValueTask<ServiceResult> WriteAttributeCoreAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken = default)
        {
            if (attributeId == Attributes.Value && m_writeOperationExecutor != null)
            {
                return new ValueTask<ServiceResult>(ServiceResult.Create(
                    StatusCodes.BadNotSupported,
                    "Executor-bound asynchronous Value writes require a native asynchronous implementation."));
            }
            return new ValueTask<ServiceResult>(WriteAttributeCore(context, attributeId, indexRange, value));
        }

        /// <summary>
        /// Binds an internal executor for complete Value writes on this node.
        /// </summary>
        /// <param name="executor">The operation executor.</param>
        /// <param name="asynchronousChangeMaskNotifications">
        /// Whether asynchronous clears retain notification admission throughout dispatch.
        /// </param>
        internal void BindWriteOperationExecutor(
            NodeWriteOperationExecutor executor,
            bool asynchronousChangeMaskNotifications = false)
        {
            m_writeOperationExecutor = executor ?? throw new ArgumentNullException(nameof(executor));
            if (asynchronousChangeMaskNotifications)
            {
                Volatile.Write(ref m_asynchronousChangeMaskNotifications, 1);
            }
        }

        /// <summary>
        /// Marks change-mask notifications for dispatch after an executor-bound Value write releases admission.
        /// </summary>
        protected bool DeferChangeMaskNotificationsUntilWriteAdmissionEnds()
        {
            if (m_writeOperationExecutor is null)
            {
                return false;
            }

            Volatile.Write(ref m_asynchronousChangeMaskNotifications, 1);
            return true;
        }

        /// <summary>
        /// Write the value for any non-value attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="value">The value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected virtual ServiceResult WriteNonValueAttribute(
            ISystemContext context,
            uint attributeId,
            Variant value)
        {
            ServiceResult result = ServiceResult.Good;

            switch (attributeId)
            {
                case Attributes.NodeId:
                    if (!value.TryGetValue(out NodeId nodeId))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.NodeId) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<NodeId>? onWriteNodeId = OnWriteNodeId;

                    if (onWriteNodeId != null)
                    {
                        result = onWriteNodeId(context, this, ref nodeId);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        // Through the property so the change mask is raised and
                        // monitored items on the attribute are notified.
                        NodeId = nodeId;
                    }

                    return result;
                case Attributes.NodeClass:
                    if (!value.TryGetValue(out NodeClass nodeClass))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.NodeClass) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<NodeClass>? onWriteNodeClass = OnWriteNodeClass;

                    if (onWriteNodeClass != null)
                    {
                        result = onWriteNodeClass(context, this, ref nodeClass);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        NodeClass = nodeClass;
                    }

                    return result;
                case Attributes.BrowseName:
                    if (!value.TryGetValue(out QualifiedName browseName))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.BrowseName) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<QualifiedName>? onWriteBrowseName = OnWriteBrowseName;

                    if (onWriteBrowseName != null)
                    {
                        result = onWriteBrowseName(context, this, ref browseName);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        BrowseName = browseName;
                    }

                    return result;
                case Attributes.DisplayName:
                    if (!value.TryGetValue(out LocalizedText displayName))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.DisplayName) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<LocalizedText>? onWriteDisplayName
                        = OnWriteDisplayName;

                    if (onWriteDisplayName != null)
                    {
                        result = onWriteDisplayName(context, this, ref displayName);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        DisplayName = displayName;
                    }

                    return result;
                case Attributes.Description:
                    if (!value.TryGetValue(out LocalizedText description))
                    {
                        if (!value.IsNull)
                        {
                            return StatusCodes.BadTypeMismatch;
                        }
                        description = LocalizedText.Null;
                    }

                    if ((WriteMask & AttributeWriteMask.Description) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<LocalizedText>? onWriteDescription
                        = OnWriteDescription;

                    if (onWriteDescription != null)
                    {
                        result = onWriteDescription(context, this, ref description);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        Description = description;
                    }

                    return result;
                case Attributes.WriteMask:
                    if (!value.TryGetValue(out uint writeMask32))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.WriteMask) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    var writeMask = (AttributeWriteMask)writeMask32;

                    NodeAttributeEventHandler<AttributeWriteMask>? onWriteWriteMask
                        = OnWriteWriteMask;

                    if (onWriteWriteMask != null)
                    {
                        result = onWriteWriteMask(context, this, ref writeMask);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        WriteMask = writeMask;
                    }

                    return result;
                case Attributes.UserWriteMask:
                    if (!value.TryGetValue(out uint userWriteMask32))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.UserWriteMask) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    var userWriteMask = (AttributeWriteMask)userWriteMask32;
                    NodeAttributeEventHandler<AttributeWriteMask>? onWriteUserWriteMask
                        = OnWriteUserWriteMask;

                    if (onWriteUserWriteMask != null)
                    {
                        result = onWriteUserWriteMask(context, this, ref userWriteMask);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        UserWriteMask = userWriteMask;
                    }

                    return result;
                case Attributes.RolePermissions:
                    if (!value.TryGetValue(out ArrayOf<ExtensionObject> rolePermissionsArray))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    var buffer = new RolePermissionType[rolePermissionsArray.Count];
                    for (int ii = 0; ii < rolePermissionsArray.Count; ii++)
                    {
                        if (!rolePermissionsArray[ii].TryGetValue(out RolePermissionType? rolePermission))
                        {
                            return StatusCodes.BadTypeMismatch;
                        }
                        buffer[ii] = rolePermission!;
                    }
                    ArrayOf<RolePermissionType> rolePermissions = buffer.ToArrayOf();

                    if ((WriteMask & AttributeWriteMask.RolePermissions) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? onWriteRolePermissions =
                        OnWriteRolePermissions;

                    if (onWriteRolePermissions != null)
                    {
                        result = onWriteRolePermissions(context, this, ref rolePermissions);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        SetRolePermissions(rolePermissions);
                        m_changeMasks |= NodeStateChangeMasks.NonValue | NodeStateChangeMasks.RolePermissions;
                    }

                    return result;
                case Attributes.AccessRestrictions:
                    AccessRestrictionType? accessRestrictions = null;
                    if (value.TryGetValue(out ushort accessRestrictions16))
                    {
                        accessRestrictions = (AccessRestrictionType)accessRestrictions16;
                    }
                    else if (value.TryGetValue(out uint accessRestrictions32))
                    {
                        accessRestrictions = (AccessRestrictionType)accessRestrictions32;
                    }
                    else if (!value.IsNull)
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.AccessRestrictions) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<AccessRestrictionType?>? onWriteAccessRestrictions =
                        OnWriteAccessRestrictions;

                    if (onWriteAccessRestrictions != null)
                    {
                        result = onWriteAccessRestrictions(context, this, ref accessRestrictions);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        SetAccessRestrictions(accessRestrictions);
                        m_changeMasks |= NodeStateChangeMasks.NonValue;
                    }

                    return result;
                default:
                    return StatusCodes.BadAttributeIdInvalid;
            }
        }

        /// <summary>
        /// Write the value for the value attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="value">The value.</param>
        /// <param name="statusCode">The status code.</param>
        /// <param name="sourceTimestamp">The source timestamp.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected virtual ServiceResult WriteValueAttribute(
            ISystemContext context,
            NumericRange indexRange,
            Variant value,
            StatusCode statusCode,
            DateTimeUtc sourceTimestamp)
        {
            return StatusCodes.BadAttributeIdInvalid;
        }

        /// <summary>
        /// Finds the child by a path constructed from the symbolic names.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="symbolicPath">The symbolic path.</param>
        /// <returns>The matching child. Null if the no child was found.</returns>
        /// <remarks>
        /// This method assumes the symbolicPath consists of symbolic names separated by a slash ('/').
        /// Leading and trailing slashes are ignored.
        /// </remarks>
        public virtual BaseInstanceState? FindChildBySymbolicName(
            ISystemContext context,
            string symbolicPath)
        {
            // check for null.
            if (string.IsNullOrEmpty(symbolicPath))
            {
                return null;
            }

            // strip out leading slashes.
            int start = 0;

            while (start < symbolicPath.Length)
            {
                if (symbolicPath[start] != '/')
                {
                    break;
                }

                start++;
            }

            // check if nothing left in path.
            if (start >= symbolicPath.Length)
            {
                return null;
            }

            // find next slash.
            int end = start + 1;

            while (end < symbolicPath.Length)
            {
                if (symbolicPath[end] == '/')
                {
                    break;
                }

                end++;
            }

            // extract the symbolic name for the top level.
            string symbolicName = symbolicPath;

            if (start > 0 || end < symbolicPath.Length)
            {
                symbolicName = symbolicPath[start..end];
            }

            // find the top level child.
            var children = new List<BaseInstanceState>();
            GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                BaseInstanceState child = children[ii];

                if (child.SymbolicName == symbolicName)
                {
                    // check if additional path elements remain.
                    if (end < symbolicPath.Length - 1)
                    {
                        return child.FindChildBySymbolicName(context, symbolicPath[(end + 1)..]);
                    }

                    return child;
                }
            }

            return null;
        }

        /// <summary>
        /// Finds the child with the specified browse name
        /// </summary>
        /// <param name="context">The context to use.</param>
        /// <param name="browseName">The browse name.</param>
        /// <returns>The target if found. Null otherwise.</returns>
        public virtual BaseInstanceState? FindChild(ISystemContext context, QualifiedName browseName)
        {
            return FindChild(context, browseName, false, null);
        }

        /// <summary>
        /// Finds the child whose browse name equals <paramref name="browseName"/>, namespace
        /// index included.
        /// </summary>
        /// <remarks>
        /// Types with generated child slots override <see cref="FindChild(ISystemContext, QualifiedName)"/>
        /// and resolve those slots by <see cref="QualifiedName.Name"/> only, and do not search the
        /// child list for such a name. This method accepts a slot only when its full browse name
        /// matches and otherwise searches the child list, so it finds the same children as
        /// comparing the browse names of <see cref="GetChildren"/>.
        /// </remarks>
        /// <param name="context">The context to use.</param>
        /// <param name="browseName">The browse name.</param>
        /// <returns>The child if found. Null otherwise.</returns>
        public BaseInstanceState? FindChildWithQualifiedName(ISystemContext context, QualifiedName browseName)
        {
            if (browseName.IsNull)
            {
                return null;
            }

            BaseInstanceState? child = FindChild(context, browseName, false, null);
            if (child != null && child.BrowseName == browseName)
            {
                return child;
            }

            if (Volatile.Read(ref m_childrenLock) is not { } childrenLock)
            {
                return null;
            }

            lock (childrenLock)
            {
                if (m_children == null)
                {
                    return null;
                }

                return m_children.Count >= kChildNameIndexThreshold
                    ? FindIndexedChild(m_children, browseName)
                    : FindFirstChild(m_children, browseName);
            }
        }

        /// <summary>
        /// Finds the child with the specified browse path.
        /// </summary>
        /// <param name="context">The context to use.</param>
        /// <param name="browsePath">The browse path.</param>
        /// <param name="index">The current position in the browse path.</param>
        /// <returns>The target if found. Null otherwise.</returns>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public virtual BaseInstanceState? FindChild(
            ISystemContext context,
            ArrayOf<QualifiedName> browsePath,
            int index)
        {
            if (index is < 0 or >= int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            BaseInstanceState? instance = FindChild(context, browsePath[index], false, null);

            if (instance != null)
            {
                if (browsePath.Count == index + 1)
                {
                    return instance;
                }

                return instance.FindChild(context, browsePath, index + 1);
            }

            return null;
        }

        /// <summary>
        /// Finds or creates the child with the specified browse name.
        /// </summary>
        /// <remarks>
        /// A caller that overwrites the child's NodeId immediately afterwards -
        /// a node copy is the canonical case - passes <c>false</c> for
        /// <paramref name="assignInstanceNodeIds"/> so the
        /// <see cref="ISystemContext.NodeIdFactory"/> is never asked for an
        /// identifier that is about to be discarded.
        /// </remarks>
        /// <param name="context">The context to use.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="assignInstanceNodeIds">
        /// Whether a newly created child may be given a per-instance NodeId.
        /// Defaults to <c>true</c>, which is what materialising a child onto a
        /// live tree wants.
        /// </param>
        /// <returns>The child if available. Null otherwise.</returns>
        /// <exception cref="InvalidOperationException">The parent is being removed.</exception>
        public virtual BaseInstanceState? CreateChild(
            ISystemContext context,
            QualifiedName browseName,
            bool assignInstanceNodeIds = true)
        {
            if (browseName.IsNull)
            {
                return null;
            }

            using var attachment = new ChildAttachment(this);
            return FindChild(context, browseName, true, null, assignInstanceNodeIds);
        }

        /// <summary>
        /// Creates or replaces the child with the same browse name.
        /// </summary>
        /// <param name="context">The context to use.</param>
        /// <param name="child">The child to add or replace.</param>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="InvalidOperationException">The parent or replacement is being removed.</exception>
        public virtual void ReplaceChild(ISystemContext context, BaseInstanceState child)
        {
            if (child == null || child.BrowseName.IsNull)
            {
                throw new ArgumentException("Cannot replace child without a browse name.");
            }

            using var attachment = new ChildAttachment(this, child);
            FindChild(context, child.BrowseName, true, child);
        }

        /// <summary>
        /// Replaces a child which is held in a generated, explicitly defined
        /// slot rather than in the ordinary child collection.
        /// </summary>
        /// <remarks>
        /// Returns <c>false</c> for an ordinary child so that importing a node
        /// does not evict an application-authored child which happens to share
        /// its browse name. A slot which cannot hold the replacement directly,
        /// because it is not of the slot's generated class, materializes a new
        /// typed child copied from the replacement; that typed child is returned
        /// through <paramref name="adopted"/> and represents the replacement
        /// from then on. A previously held child is detached first, so it is
        /// never overwritten in place and is reported through
        /// <paramref name="replaced"/>.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="replacement">The replacement child.</param>
        /// <param name="replaced">The displaced explicitly defined child.</param>
        /// <param name="adopted">
        /// The child the slot holds afterwards: the replacement itself, or the
        /// typed child copied from it.
        /// </param>
        /// <param name="explicitSlotFound">
        /// Whether the browse name maps to an explicitly defined child slot.
        /// </param>
        /// <returns>
        /// <c>true</c> when an explicitly defined child was replaced.
        /// </returns>
        internal bool TryReplaceExplicitlyDefinedChild(
            ISystemContext context,
            BaseInstanceState replacement,
            out BaseInstanceState? replaced,
            out BaseInstanceState? adopted,
            out bool explicitSlotFound)
        {
            replaced = null;
            adopted = null;
            explicitSlotFound = false;

            using var attachment = new ChildAttachment(this, replacement);
            BaseInstanceState? existing = FindChild(
                context,
                replacement.BrowseName,
                createOrReplace: false,
                replacement: null);
            if (existing is not null)
            {
                if (ContainsBaseChildReference(existing))
                {
                    // An ordinary child, not a slot: never evict one.
                    return false;
                }
                if (existing.BrowseName != replacement.BrowseName)
                {
                    // A state may dispatch on the browse name alone and offer
                    // a slot declared in another namespace.
                    return false;
                }
            }

            BaseInstanceState? detached = null;
            if (existing is not null && !ReferenceEquals(existing, replacement))
            {
                // A slot which cannot adopt the replacement directly would copy
                // it onto the held child, or ignore it. Empty the slot so it
                // materializes a fresh typed child and the held child survives
                // unchanged for the caller.
                RemoveChild(existing);
                if (FindChild(
                    context,
                    replacement.BrowseName,
                    createOrReplace: false,
                    replacement: null) is null)
                {
                    detached = existing;
                }
            }

            // A state which declares the child adopts the replacement into its
            // slot, or materializes a typed child copied from it; the base
            // implementation appends it to the ordinary child collection.
            BaseInstanceState? slotChild = FindChild(
                context,
                replacement.BrowseName,
                createOrReplace: true,
                replacement);
            if (slotChild is null ||
                ContainsBaseChildReference(slotChild) ||
                (!ReferenceEquals(slotChild, replacement) &&
                    (ReferenceEquals(slotChild, existing) ||
                        slotChild.BrowseName != replacement.BrowseName)))
            {
                // Either there was no slot, or the slot kept its child without
                // taking anything over from the replacement.
                if (slotChild is not null && ContainsBaseChildReference(slotChild))
                {
                    // Undo the append so the caller can attach the child the
                    // ordinary way.
                    RemoveChild(slotChild);
                }
                if (detached is not null)
                {
                    // Restore the held child into its slot.
                    FindChild(context, detached.BrowseName, createOrReplace: true, detached);
                }
                return false;
            }

            explicitSlotFound = true;
            adopted = slotChild;
            if (existing is not null &&
                !ReferenceEquals(existing, replacement) &&
                !ReferenceEquals(existing, slotChild))
            {
                existing.Parent = null;
                replaced = existing;
            }
            return true;
        }

        private bool ContainsBaseChildReference(BaseInstanceState child)
        {
            if (Volatile.Read(ref m_childrenLock) is not { } childrenLock)
            {
                return false;
            }

            lock (childrenLock)
            {
                if (m_children is null)
                {
                    return false;
                }
                for (int ii = 0; ii < m_children.Count; ii++)
                {
                    if (ReferenceEquals(m_children[ii], child))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Gets whether the child is held in a generated, explicitly defined
        /// slot of this node rather than in the ordinary child collection.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="child">The child to test.</param>
        /// <returns><c>true</c> when the child occupies a generated slot.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="child"/> is <see langword="null"/>.
        /// </exception>
        public bool IsExplicitlyDefinedChild(ISystemContext context, BaseInstanceState child)
        {
            if (child is null)
            {
                throw new ArgumentNullException(nameof(child));
            }

            return !ContainsBaseChildReference(child) &&
                ReferenceEquals(
                    FindChild(
                        context,
                        child.BrowseName,
                        createOrReplace: false,
                        replacement: null),
                    child);
        }

        /// <summary>
        /// Stores a child of a new node in the generated slot with the browse
        /// name, or in the child collection if there is no such slot.
        /// </summary>
        internal void SetExplicitlyDefinedChild(
            ISystemContext context,
            string slotName,
            BaseInstanceState child)
        {
            FindChild(
                context,
                new QualifiedName(slotName),
                createOrReplace: true,
                child,
                assignInstanceNodeIds: false);
        }

        /// <summary>
        /// Adds a child to the node.
        /// </summary>
        /// <exception cref="InvalidOperationException">The parent or child is being removed.</exception>
        public void AddChild(BaseInstanceState child)
        {
            using var attachment = new ChildAttachment(this, child);
            if (!ReferenceEquals(child.Parent, this))
            {
                child.Parent = this;

                if (child.ReferenceTypeId.IsNull)
                {
                    child.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                }
            }

            lock (GetOrCreateChildrenLock())
            {
                (m_children ??= []).Add(child);
                m_changeMasks |= NodeStateChangeMasks.Children;

                if (m_children.Count > kChildNameIndexThreshold &&
                    s_childNameIndexes.TryGetValue(m_children, out ChildNameIndex? index))
                {
                    index.OnAdded(m_children, child);
                }
            }
        }

        /// <summary>
        /// Assigns an explicitly defined child under the same removal reservation as <see cref="AddChild"/>.
        /// </summary>
        /// <typeparam name="TChild">The type of child accepted by the slot.</typeparam>
        /// <param name="slot">The backing field of the child property.</param>
        /// <param name="value">The new child, or <see langword="null"/> to detach the current child.</param>
        /// <exception cref="InvalidOperationException">A new child is assigned during removal.</exception>
        protected void SetTypedChild<TChild>(ref TChild? slot, TChild? value)
            where TChild : BaseInstanceState
        {
            if (ReferenceEquals(slot, value))
            {
                return;
            }

            // Removal must still be able to clear a captured slot.
            using ChildAttachment? attachment = value is null ? null : new ChildAttachment(this, value);
            ChangeMasks |= NodeStateChangeMasks.Children;
            slot = value;
        }

        /// <summary>
        /// Excludes direct child additions while a manager validates and removes a captured subtree.
        /// </summary>
        internal bool TrySuspendChildAttachments()
        {
            return m_childAttachments.TryClose();
        }

        /// <summary>
        /// Releases the manager's reservation after removal or failed validation.
        /// </summary>
        internal void ResumeChildAttachments()
        {
            m_childAttachments.Reopen();
        }

        private readonly struct ChildAttachment : IDisposable
        {
            public ChildAttachment(NodeState parent, NodeState? child = null)
            {
                if (!parent.m_childAttachments.TryEnter())
                {
                    throw new InvalidOperationException("Cannot attach a child while its parent is being removed.");
                }
                if (child != null && !child.m_childAttachments.TryEnter())
                {
                    parent.m_childAttachments.Exit();
                    throw new InvalidOperationException("Cannot attach a child that is being removed.");
                }
                m_parent = parent;
                m_child = child;
            }

            public void Dispose()
            {
                m_child?.m_childAttachments.Exit();
                m_parent.m_childAttachments.Exit();
            }

            private readonly NodeState m_parent;
            private readonly NodeState? m_child;
        }

        /// <summary>
        /// Creates a property and adds it to the node.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <typeparam name="TBuilder">VariantBuilder, StructureBuilder or ENnumerationBuilder</typeparam>
        public PropertyState AddProperty<T, TBuilder>(string propertyName, NodeId dataTypeId, int valueRank)
            where TBuilder : struct, IVariantBuilder<T>
        {
            PropertyState property = new PropertyState<T>.Implementation<TBuilder>(this)
            {
                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                ModellingRuleId = default,
                TypeDefinitionId = VariableTypeIds.PropertyType,
                SymbolicName = propertyName,
                NodeId = default,
                BrowseName = QualifiedName.From(propertyName),
                DisplayName = LocalizedText.From(propertyName),
                Description = default,
                WriteMask = 0,
                UserWriteMask = 0,
                Value = default!,
                DataType = dataTypeId,
                ValueRank = valueRank,
                ArrayDimensions = default,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                MinimumSamplingInterval = MinimumSamplingIntervals.Indeterminate,
                Historizing = false
            };

            AddChild(property);

            return property;
        }

        /// <summary>
        /// Removes an explicitly defined child from the node.
        /// </summary>
        protected virtual void RemoveExplicitlyDefinedChild(BaseInstanceState child)
        {
            // no explicitly defined children on base type.
        }

        /// <summary>
        /// Removes a child from the node.
        /// </summary>
        public virtual void RemoveChild(BaseInstanceState child)
        {
            lock (GetOrCreateChildrenLock())
            {
                if (m_children != null)
                {
                    for (int ii = 0; ii < m_children.Count; ii++)
                    {
                        if (ReferenceEquals(m_children[ii], child))
                        {
                            child.Parent = null;
                            m_children.RemoveAt(ii);
                            m_changeMasks |= NodeStateChangeMasks.Children;

                            if (s_childNameIndexes.TryGetValue(m_children, out ChildNameIndex? index))
                            {
                                index.OnRemoved(m_children, child);
                            }
                            return;
                        }
                    }
                }

                RemoveExplicitlyDefinedChild(child);
            }
        }

        /// <summary>
        /// Finds the child with the specified browse and assigns the values from any variables in the hierachy of the source.
        /// </summary>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue(
            ISystemContext context,
            string? browseName,
            BaseInstanceState? source,
            bool copy)
        {
            return SetChildValue(context, QualifiedName.From(browseName ?? string.Empty), source, copy);
        }

        /// <summary>
        /// Finds the child with the specified browse and assigns the values from any variables in the hierachy of the source.
        /// </summary>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue(
            ISystemContext context,
            QualifiedName browseName,
            BaseInstanceState? source,
            bool copy)
        {
            if (source == null)
            {
                return false;
            }

            if (CreateChild(context, browseName) is not BaseInstanceState child)
            {
                return false;
            }

            if (child is BaseVariableState variable && source is BaseVariableState sourceVariable)
            {
                if (copy)
                {
                    variable.Value = CoreUtils.Clone(sourceVariable.Value);
                }
                else
                {
                    variable.Value = sourceVariable.Value;
                }
            }

            var children = new List<BaseInstanceState>();
            source.GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                child.SetChildValue(context, children[ii].BrowseName, children[ii], copy);
            }

            return true;
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue(
            ISystemContext context,
            string browseName,
            Variant value,
            bool copy)
        {
            return SetChildValue(context, QualifiedName.From(browseName), value, copy);
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue(
            ISystemContext context,
            QualifiedName browseName,
            Variant value,
            bool copy)
        {
            if (CreateChild(context, browseName) is not BaseVariableState child)
            {
                return false;
            }

            child.Value = value;
            return true;
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue<T>(
            ISystemContext context,
            string browseName,
            T value,
            bool copy) where T : IEncodeable
        {
            return SetChildValue(context, QualifiedName.From(browseName), value, copy);
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue<T>(
            ISystemContext context,
            QualifiedName browseName,
            T value,
            bool copy) where T : IEncodeable
        {
            if (CreateChild(context, browseName) is not BaseVariableState child)
            {
                return false;
            }

            child.Value = Variant.FromStructure(value, copy);
            return true;
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue<T>(
            ISystemContext context,
            string browseName,
            ArrayOf<T> value,
            bool copy) where T : IEncodeable
        {
            return SetChildValue(context, QualifiedName.From(browseName), value, copy);
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue<T>(
            ISystemContext context,
            QualifiedName browseName,
            ArrayOf<T> value,
            bool copy) where T : IEncodeable
        {
            if (CreateChild(context, browseName) is not BaseVariableState child)
            {
                return false;
            }

            child.Value = Variant.FromStructure(value, copy);
            return true;
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue<T>(
            ISystemContext context,
            string browseName,
            T value) where T : struct, Enum
        {
            return SetChildValue(context, QualifiedName.From(browseName), value);
        }

        /// <summary>
        /// Finds the child variable with the specified browse and assigns the value to it.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>False if the child does not exist or is not a variable.</returns>
        /// <remarks>Creates the child if does not already exist.</remarks>
        public bool SetChildValue<T>(
            ISystemContext context,
            QualifiedName browseName,
            T value) where T : struct, Enum
        {
            if (CreateChild(context, browseName) is not BaseVariableState child)
            {
                return false;
            }

            child.Value = Variant.From(value);
            return true;
        }

        /// <summary>
        /// Reads the attribute of the child node.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="relativePath">The relative path.</param>
        /// <param name="index">The index.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="dataValue">The data value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status
        /// code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        public virtual ServiceResult ReadChildAttribute(
            ISystemContext context,
            ArrayOf<QualifiedName> relativePath,
            int index,
            uint attributeId,
            ref DataValue dataValue)
        {
            // check if reading attributes of current node.
            if (index >= relativePath.Count)
            {
                return ReadAttribute(context, attributeId, default, default, ref dataValue);
            }

            // find the child at the current level.
            BaseInstanceState? child = FindChild(context, relativePath[index], false, null);

            if (child == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            // recursively search child nodes.
            ServiceResult result = child.ReadChildAttribute(
                context,
                relativePath,
                index + 1,
                attributeId,
                ref dataValue);

            if (ServiceResult.IsBad(result))
            {
                return result;
            }

            // success.
            return StatusCodes.Good;
        }

        /// <summary>
        /// Writes the value of the child attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="componentPath">The component path.</param>
        /// <param name="index">The index.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="value">The value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        public ServiceResult WriteChildAttribute(
            ISystemContext context,
            ArrayOf<QualifiedName> componentPath,
            int index,
            uint attributeId,
            DataValue value)
        {
            // check if writing attributes of the current node. The condition was
            // inverted, so the path was never followed into the children.
            if (index >= componentPath.Count)
            {
                return WriteAttribute(context, attributeId, default, value);
            }

            // find the child at the current level. FindChild also reaches the children
            // generated types keep in fields, which are not stored in m_children.
            BaseInstanceState? child = FindChild(context, componentPath[index], false, null);

            if (child == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            // recursively update children.
            return child.WriteChildAttribute(
                context,
                componentPath,
                index + 1,
                attributeId,
                value);
        }

        /// <summary>
        /// Returns true if the reference exists.
        /// </summary>
        /// <param name="referenceTypeId">The type of reference.</param>
        /// <param name="isInverse">Whether the reference is an inverse reference.</param>
        /// <param name="targetId">The target of the reference.</param>
        /// <returns>True if the reference exists.</returns>
        public bool ReferenceExists(NodeId referenceTypeId, bool isInverse, ExpandedNodeId targetId)
        {
            lock (m_referencesLock)
            {
                ReferenceDictionary<object?>? references = m_references;
                if (references == null || referenceTypeId.IsNull || targetId.IsNull)
                {
                    return false;
                }

                return references.ContainsKey(
                    new NodeStateReference(referenceTypeId, isInverse, targetId));
            }
        }

        /// <summary>
        /// Adds a reference.
        /// </summary>
        /// <param name="referenceTypeId">Type of the reference.</param>
        /// <param name="isInverse">If set to <c>true</c> the reference is an inverse reference.</param>
        /// <param name="targetId">The target of the reference.</param>
        /// <exception cref="ArgumentNullException"></exception>
        public void AddReference(NodeId referenceTypeId, bool isInverse, ExpandedNodeId targetId)
        {
            if (referenceTypeId.IsNull)
            {
                throw new ArgumentNullException(nameof(referenceTypeId));
            }

            if (targetId.IsNull)
            {
                throw new ArgumentNullException(nameof(targetId));
            }

            lock (m_referencesLock)
            {
                GetWritableReferences().Add(
                    new NodeStateReference(referenceTypeId, isInverse, targetId),
                    null);
            }

            m_changeMasks |= NodeStateChangeMasks.References;

            OnReferenceAdded?.Invoke(this, referenceTypeId, isInverse, targetId);
        }

        /// <summary>
        /// Adds a reference unless an identical one already exists.
        /// </summary>
        /// <remarks>
        /// The existence check and the insert happen under the same lock, so concurrent
        /// callers cannot both observe the reference as missing and both add it. Callers
        /// that pair <see cref="ReferenceExists"/> with
        /// <see cref="AddReference(NodeId, bool, ExpandedNodeId)"/> themselves must use this
        /// method instead: the two calls each guard themselves, but the pair does not.
        /// </remarks>
        /// <param name="referenceTypeId">Type of the reference.</param>
        /// <param name="isInverse">If set to <c>true</c> the reference is an inverse reference.</param>
        /// <param name="targetId">The target of the reference.</param>
        /// <returns>True if the reference was added, false if it already existed.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        public bool AddReferenceIfMissing(
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId)
        {
            return AddReferenceIfMissing(referenceTypeId, isInverse, targetId, out _);
        }

        /// <summary>
        /// Reports whether storage changed before invoking the reference observer.
        /// </summary>
        internal bool AddReferenceIfMissing(
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            out bool added)
        {
            added = false;
            if (referenceTypeId.IsNull)
            {
                throw new ArgumentNullException(nameof(referenceTypeId));
            }

            if (targetId.IsNull)
            {
                throw new ArgumentNullException(nameof(targetId));
            }

            var reference = new NodeStateReference(referenceTypeId, isInverse, targetId);

            lock (m_referencesLock)
            {
                ReferenceDictionary<object?> references = GetWritableReferences();

                if (references.ContainsKey(reference))
                {
                    return false;
                }

                references.Add(reference, null);
                added = true;
            }

            m_changeMasks |= NodeStateChangeMasks.References;

            OnReferenceAdded?.Invoke(this, referenceTypeId, isInverse, targetId);

            return true;
        }

        /// <summary>
        /// Removes a reference.
        /// </summary>
        /// <param name="referenceTypeId">Type of the reference.</param>
        /// <param name="isInverse">If set to <c>true</c> the reference is an inverse reference.</param>
        /// <param name="targetId">The target of the reference.</param>
        /// <exception cref="ArgumentNullException"></exception>
        public bool RemoveReference(NodeId referenceTypeId, bool isInverse, ExpandedNodeId targetId)
        {
            if (referenceTypeId.IsNull)
            {
                throw new ArgumentNullException(nameof(referenceTypeId));
            }

            if (targetId.IsNull)
            {
                throw new ArgumentNullException(nameof(targetId));
            }

            bool removed;

            lock (m_referencesLock)
            {
                EnsureReferencesMutable();
                removed = m_references?.Remove(
                    new NodeStateReference(referenceTypeId, isInverse, targetId)) == true;
                if (removed)
                {
                    m_referenceRevision++;
                }
            }

            if (!removed)
            {
                return false;
            }

            m_changeMasks |= NodeStateChangeMasks.References;

            // Raised outside the lock, matching AddReference. A handler is free to call back
            // into this node - or into another one that browses this one - and raising it
            // while m_referencesLock is held makes that a lock-ordering cycle against
            // CreateBrowser, which takes the browse lock and then this one.
            OnReferenceRemoved?.Invoke(this, referenceTypeId, isInverse, targetId);

            return true;
        }

        /// <summary>
        /// Adds a list of references (ignores duplicates).
        /// </summary>
        /// <param name="references">The list of references to add.</param>
        /// <exception cref="ArgumentNullException"><paramref name="references"/> is <c>null</c>.</exception>
        public void AddReferences(IList<IReference> references)
        {
            if (references == null)
            {
                throw new ArgumentNullException(nameof(references));
            }

            var addedReferences = new List<IReference>();

            lock (m_referencesLock)
            {
                ReferenceDictionary<object?> table = GetWritableReferences();

                for (int ii = 0; ii < references.Count; ii++)
                {
                    if (!table.ContainsKey(references[ii]))
                    {
                        table.Add(references[ii], null);
                        addedReferences.Add(references[ii]);
                    }
                }
            }

            foreach (IReference addedReference in addedReferences)
            {
                OnReferenceAdded?.Invoke(
                    this,
                    addedReference.ReferenceTypeId,
                    addedReference.IsInverse,
                    addedReference.TargetId);
            }

            m_changeMasks |= NodeStateChangeMasks.References;
        }

        /// <summary>
        /// Removes all references of the specified type.
        /// </summary>
        /// <param name="referenceTypeId">Type of the reference.</param>
        /// <param name="isInverse">If set to <c>true</c> the reference is an inverse reference.</param>
        /// <exception cref="ArgumentNullException"></exception>
        public bool RemoveReferences(NodeId referenceTypeId, bool isInverse)
        {
            if (referenceTypeId.IsNull)
            {
                throw new ArgumentNullException(nameof(referenceTypeId));
            }

            List<IReference> refsToRemove;

            lock (m_referencesLock)
            {
                EnsureReferencesMutable();
                if (m_references is not { } references)
                {
                    return false;
                }

                refsToRemove =
                [
                    .. references
                        .Select(r => r.Key)
                        .Where(
                            r => r.ReferenceTypeId == referenceTypeId && r.IsInverse == isInverse)
                ];
                foreach (IReference reference in refsToRemove)
                {
                    references.Remove(reference);
                }
                if (refsToRemove.Count != 0)
                {
                    m_referenceRevision++;
                    m_changeMasks |= NodeStateChangeMasks.References;
                }
            }

            foreach (IReference reference in refsToRemove)
            {
                OnReferenceRemoved?.Invoke(this, reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
            }

            return refsToRemove.Count != 0;
        }

        /// <summary>
        /// Populates a list with the children that belong to the node.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="children">The list of children to populate.</param>
        /// <remarks>
        /// This method returns the children that are in memory and does not attempt to
        /// access an underlying system. The PopulateBrowser method is used to discover those references.
        /// </remarks>
        public virtual void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
        {
            if (Volatile.Read(ref m_childrenLock) is not { } childrenLock)
            {
                return;
            }

            lock (childrenLock)
            {
                if (m_children != null)
                {
                    for (int ii = 0; ii < m_children.Count; ii++)
                    {
                        children.Add(m_children[ii]);
                    }
                }
            }
        }

        /// <summary>
        /// Populates a list with the non-child related references that belong to the node.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="references">The list of references to populate.</param>
        /// <remarks>
        /// <para>
        /// This method only returns references that are not implied by the parent-child
        /// relation or references which are intrinsic to the NodeState classes (e.g. HasTypeDefinition)
        /// </para>
        /// <para>
        /// This method also only returns the reference that are in memory and does not attempt to
        /// access an underlying system. The PopulateBrowser method is used to discover those references.
        /// </para>
        /// </remarks>
        public virtual void GetReferences(ISystemContext context, IList<IReference> references)
        {
            lock (m_referencesLock)
            {
                if (context is INodeStateReferenceView view &&
                    view.TryGetReferences(this, out ArrayOf<IReference> capturedReferences))
                {
                    foreach (IReference reference in capturedReferences)
                    {
                        references.Add(reference);
                    }
                }
                else if (m_references is { } table)
                {
                    foreach (IReference reference in table.Keys)
                    {
                        references.Add(reference);
                    }
                }
            }
        }

        /// <summary>
        /// Returns any references with the specified reference type and direction.
        /// </summary>
        /// <param name="context">The context for accessing the node.</param>
        /// <param name="references">The destination for matching references.</param>
        /// <param name="referenceTypeId">The reference type identifier.</param>
        /// <param name="isInverse">The inverse flag supplied by the caller.</param>
        public virtual void GetReferences(
            ISystemContext context,
            IList<IReference> references,
            NodeId referenceTypeId,
            bool isInverse)
        {
            lock (m_referencesLock)
            {
                if (context is INodeStateReferenceView view &&
                    view.TryGetReferences(this, out ArrayOf<IReference> capturedReferences))
                {
                    foreach (IReference reference in capturedReferences)
                    {
                        if (reference.IsInverse == isInverse && reference.ReferenceTypeId == referenceTypeId)
                        {
                            references.Add(reference);
                        }
                    }
                }
                else if (m_references is { } table)
                {
                    foreach (IReference reference in table.Keys)
                    {
                        if (isInverse == reference.IsInverse &&
                            reference.ReferenceTypeId == referenceTypeId)
                        {
                            references.Add(reference);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Finds the child with the specified browse name.
        /// </summary>
        /// <remarks>
        /// A type that declares children overrides this method, resolves the
        /// ones it declares, and forwards everything else to the base. It must
        /// pass <paramref name="assignInstanceNodeIds"/> on to every
        /// <c>CreateOrReplace&lt;Child&gt;</c> helper it calls: a caller that
        /// overwrites the child's NodeId immediately afterwards - a node copy is
        /// the canonical case - declines assignment so the
        /// <see cref="ISystemContext.NodeIdFactory"/> is never asked for an
        /// identifier that is about to be discarded.
        /// </remarks>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="browseName">The browse name of the children to add.</param>
        /// <param name="createOrReplace">if set to <c>true</c> and the child does
        /// not exist then the child is created or replaced with the provided
        /// replacement.</param>
        /// <param name="replacement">The replacement to use if createOrReplace is
        /// true. If not of same type, the node state is used to initialize a new
        /// instance of the required type (for narrowing conversation to the type
        /// definition</param>
        /// <param name="assignInstanceNodeIds">
        /// Whether a newly created child may be given a per-instance NodeId.
        /// Defaults to <c>true</c>, which is what materialising a child onto a
        /// live tree wants.
        /// </param>
        /// <returns>The child.</returns>
        protected virtual BaseInstanceState? FindChild(
            ISystemContext context,
            QualifiedName browseName,
            bool createOrReplace,
            BaseInstanceState? replacement,
            bool assignInstanceNodeIds = true)
        {
            if (browseName.IsNull)
            {
                return null;
            }

            // search for existing child to replace or add to the list of children
            // that are not assigned to a sub type's properties. Unlike the sub
            // type implementations we do not create a new instance here if
            // replacement is null. TODO: should this be reconsidered?
            BaseInstanceState? found = null;
            bool adopted = false;

            // without a children lock there are no children to find or replace.
            if (Volatile.Read(ref m_childrenLock) is { } childrenLock)
            {
                lock (childrenLock)
                {
                    found = FindOrReplaceChild(browseName, createOrReplace, replacement, out adopted);
                }
            }

            if (found != null)
            {
                // A replacement has to be adopted the same way AddChild adopts
                // a new child, otherwise it keeps pointing at its old parent.
                if (adopted && !ReferenceEquals(found.Parent, this))
                {
                    found.Parent = this;

                    if (found.ReferenceTypeId.IsNull)
                    {
                        found.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                    }
                }

                return found;
            }

            if (createOrReplace && replacement != null)
            {
                AddChild(replacement);

                return replacement;
            }

            return null;
        }

        /// <summary>
        /// Finds the child with the browse name and replaces it when asked.
        /// Must be called while holding the children lock.
        /// </summary>
        private BaseInstanceState? FindOrReplaceChild(
            QualifiedName browseName,
            bool createOrReplace,
            BaseInstanceState? replacement,
            out bool adopted)
        {
            adopted = false;
            if (m_children == null)
            {
                return null;
            }

            BaseInstanceState? child = m_children.Count >= kChildNameIndexThreshold
                ? FindIndexedChild(m_children, browseName)
                : FindFirstChild(m_children, browseName);

            if (child != null && createOrReplace && replacement != null)
            {
                for (int ii = 0; ii < m_children.Count; ii++)
                {
                    if (ReferenceEquals(m_children[ii], child))
                    {
                        m_children[ii] = child = replacement;
                        break;
                    }
                }

                m_changeMasks |= NodeStateChangeMasks.Children;
                adopted = true;
                s_childNameIndexes.Remove(m_children);
            }

            return child;
        }

        /// <summary>
        /// Returns the first child in <paramref name="children"/> with the browse name.
        /// </summary>
        private static BaseInstanceState? FindFirstChild(
            List<BaseInstanceState> children,
            QualifiedName browseName)
        {
            for (int ii = 0; ii < children.Count; ii++)
            {
                if (browseName == children[ii].BrowseName)
                {
                    return children[ii];
                }
            }

            return null;
        }

        /// <summary>
        /// Returns the first child with the browse name using the browse name index of
        /// the children list, building the index when it is missing or out of date.
        /// Must be called while holding the children lock.
        /// </summary>
        private BaseInstanceState? FindIndexedChild(
            List<BaseInstanceState> children,
            QualifiedName browseName)
        {
            if (!s_childNameIndexes.TryGetValue(children, out ChildNameIndex? index) ||
                !index.IsCurrent(children))
            {
                s_childNameIndexes.Remove(children);
                index = new ChildNameIndex(this, children);
                s_childNameIndexes.Add(children, index);
            }

            if (!index.IsIndexed)
            {
                return FindFirstChild(children, browseName);
            }

            if (!index.TryFind(browseName, out BaseInstanceState? child))
            {
                return null;
            }

            if (browseName == child.BrowseName && ReferenceEquals(child.Parent, this))
            {
                return child;
            }

            // the index missed a change; fall back to the list and rebuild on next use.
            s_childNameIndexes.Remove(children);
            return FindFirstChild(children, browseName);
        }

        /// <summary>
        /// Sets the browse name and drops the browse name index of the parent, which
        /// may hold the child under its previous browse name.
        /// </summary>
        /// <remarks>
        /// Both happen under the parent's children lock, so a concurrent
        /// <see cref="FindChild(ISystemContext, QualifiedName)"/> never sees the new
        /// name together with an index that still maps the old one, and misses the child.
        /// </remarks>
        private void SetBrowseNameAndInvalidateParentIndex(QualifiedName browseName)
        {
            if (m_browseName == browseName)
            {
                m_browseName = browseName;
                return;
            }

            if (this is not BaseInstanceState { Parent: NodeState parent })
            {
                m_browseName = browseName;
                return;
            }

            // always under the parent's lock, even if it has no children yet: a rename that
            // skipped the lock could interleave with a concurrent AddChild of this node and
            // an index build, which would then keep the previous name.
            lock (parent.GetOrCreateChildrenLock())
            {
                m_browseName = browseName;

                if (parent.m_children != null)
                {
                    s_childNameIndexes.Remove(parent.m_children);
                }
            }
        }

        /// <summary>
        /// Drops the browse name index of the children list so it is rebuilt on next use.
        /// </summary>
        internal void InvalidateChildNameIndex()
        {
            // like the rename, never skip the lock: an index built concurrently with a
            // lock-free check could otherwise keep the re-parented child.
            lock (GetOrCreateChildrenLock())
            {
                if (m_children != null)
                {
                    s_childNameIndexes.Remove(m_children);
                }
            }
        }

        /// <summary>
        /// A browse name index over a large children list. It keeps the first child
        /// for each browse name, like the linear search it replaces. The index is
        /// only used for lists whose children all have the owner as parent, because
        /// the owner is told about renamed or re-parented children through
        /// <see cref="BaseInstanceState.Parent"/>. All members are accessed while
        /// holding the owner's children lock.
        /// </summary>
        private sealed class ChildNameIndex
        {
            public ChildNameIndex(NodeState owner, List<BaseInstanceState> children)
            {
                m_count = children.Count;

                var byName = new Dictionary<QualifiedName, BaseInstanceState>(children.Count);
                for (int ii = 0; ii < children.Count; ii++)
                {
                    BaseInstanceState child = children[ii];

                    if (!ReferenceEquals(child.Parent, owner))
                    {
                        // e.g. cloned children still point at the original parent.
                        return;
                    }

                    if (!byName.TryAdd(child.BrowseName, child))
                    {
                        m_hasDuplicates = true;
                    }
                }

                m_byName = byName;
            }

            /// <summary>
            /// Whether lookups can use the index; otherwise the list must be searched.
            /// </summary>
            public bool IsIndexed => m_byName != null;

            /// <summary>
            /// Whether the index still describes the children list.
            /// </summary>
            public bool IsCurrent(List<BaseInstanceState> children)
            {
                return m_byName == null || m_count == children.Count;
            }

            public bool TryFind(QualifiedName browseName, [NotNullWhen(true)] out BaseInstanceState? child)
            {
                child = null;
                return m_byName != null && m_byName.TryGetValue(browseName, out child);
            }

            /// <summary>
            /// Records a child appended to the list.
            /// </summary>
            public void OnAdded(List<BaseInstanceState> children, BaseInstanceState child)
            {
                if (m_byName == null || m_count + 1 != children.Count)
                {
                    m_count = -1;
                    return;
                }

                m_count++;
                if (!m_byName.TryAdd(child.BrowseName, child))
                {
                    m_hasDuplicates = true;
                }
            }

            /// <summary>
            /// Records a child removed from the list.
            /// </summary>
            public void OnRemoved(List<BaseInstanceState> children, BaseInstanceState child)
            {
                if (m_byName == null || m_count - 1 != children.Count)
                {
                    m_count = -1;
                    return;
                }

                m_count--;
                if (m_byName.TryGetValue(child.BrowseName, out BaseInstanceState? indexed) &&
                    ReferenceEquals(indexed, child))
                {
                    if (m_hasDuplicates)
                    {
                        // another child with the same browse name may now come first.
                        m_count = -1;
                    }
                    else
                    {
                        m_byName.Remove(child.BrowseName);
                    }
                }
            }

            private readonly Dictionary<QualifiedName, BaseInstanceState>? m_byName;
            private int m_count;
            private bool m_hasDuplicates;
        }

        private static Task ScheduleReportEventAsync(
            NodeStateReportEventAsyncHandler onReportEventAsync,
            ISystemContext context,
            NodeState node,
            IFilterTarget e)
        {
            // Keep the scheduling closure out of ReportEvent's no-sink and inline paths.
            return Task.Run(() => onReportEventAsync(context, node, e, CancellationToken.None).AsTask());
        }

        /// <summary>
        /// Gets the existing notifiers lock or publishes a fresh one using a
        /// Volatile.Read / Interlocked.CompareExchange pattern.
        /// </summary>
        /// <remarks>
        /// Safe on all TFMs and NativeAOT: no <see cref="Lazy{T}"/> or
        /// reflection involved.  Only the CAS winner's <see cref="Lock"/> is used;
        /// any concurrently-allocated candidates in other threads are discarded by the
        /// GC.  Every subsequent call returns the same published instance via
        /// <c>Volatile.Read</c>.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Lock GetOrCreateNotifiersLock()
        {
            Lock? existing = Volatile.Read(ref m_notifiersLock);
            if (existing is not null)
            {
                return existing;
            }

            var candidate = new Lock();
            return Interlocked.CompareExchange(ref m_notifiersLock, candidate, null) ?? candidate;
        }

        /// <summary>
        /// Gets the existing browse lock or publishes a fresh one using a
        /// Volatile.Read / Interlocked.CompareExchange pattern.
        /// </summary>
        /// <remarks>
        /// Safe on all TFMs and NativeAOT.  See <see cref="GetOrCreateNotifiersLock"/> for
        /// the publication guarantee.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Lock GetOrCreateBrowseLock()
        {
            Lock? existing = Volatile.Read(ref m_browseLock);
            if (existing is not null)
            {
                return existing;
            }

            var candidate = new Lock();
            return Interlocked.CompareExchange(ref m_browseLock, candidate, null) ?? candidate;
        }

        /// <summary>
        /// Gets the existing children lock or publishes a fresh one. Every path that
        /// assigns or fills <see cref="m_children"/> calls this first.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Lock GetOrCreateChildrenLock()
        {
            Lock? existing = Volatile.Read(ref m_childrenLock);
            if (existing is not null)
            {
                return existing;
            }

            var candidate = new Lock();
            return Interlocked.CompareExchange(ref m_childrenLock, candidate, null) ?? candidate;
        }

        /// <summary>
        /// Copies the children list under the children lock, or returns null when the
        /// node has no children.
        /// </summary>
        private List<BaseInstanceState>? CopyChildrenList()
        {
            if (Volatile.Read(ref m_childrenLock) is not { } childrenLock)
            {
                return null;
            }

            lock (childrenLock)
            {
                return m_children != null ? [.. m_children] : null;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NodeStateDesignMetadata GetOrCreateDesignMetadata()
        {
            NodeStateDesignMetadata? existing = Volatile.Read(ref m_designMetadata);
            if (existing is not null)
            {
                return existing;
            }

            NodeStateDesignMetadata candidate = new();
            return Interlocked.CompareExchange(ref m_designMetadata, candidate, null) ?? candidate;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NodeStateSecurityData GetOrCreateSecurityData()
        {
            NodeStateSecurityData? existing = Volatile.Read(ref m_securityData);
            if (existing is not null)
            {
                return existing;
            }

            NodeStateSecurityData candidate = new();
            return Interlocked.CompareExchange(ref m_securityData, candidate, null) ?? candidate;
        }

        /// <summary>
        /// Storage-only writes preserve the attribute service's distinct change-mask behavior.
        /// </summary>
        /// <param name="value"></param>
        private void SetRolePermissions(ArrayOf<RolePermissionType> value)
        {
            NodeStateSecurityData? data = value.IsNull
                ? Volatile.Read(ref m_securityData)
                : GetOrCreateSecurityData();
            if (data != null && data.RolePermissions != value)
            {
                data.RolePermissions = value;
                Interlocked.Increment(ref s_rolePermissionsVersion);
            }
        }

        /// <summary>
        /// Stores the role permissions of a node that was just created and is not yet part of
        /// an address space, such as a copy, an event field or a node built by a generated
        /// factory, without retiring the cached permission verdicts of the process.
        /// </summary>
        /// <remarks>
        /// <para>
        /// No permission check has seen the new node yet, so no cached verdict depends on its
        /// permissions. Setting <see cref="RolePermissions"/> instead would retire every cached
        /// verdict of the server, for example each time a session creates its diagnostics
        /// nodes, an event is created or a snapshot is taken.
        /// </para>
        /// <para>
        /// Do not call it on a node that a node manager has already published: a cached verdict
        /// would then keep granting or denying access by the old permissions. Set
        /// <see cref="RolePermissions"/> or <see cref="UserRolePermissions"/> on such a node.
        /// </para>
        /// </remarks>
        /// <param name="rolePermissions">The role permissions.</param>
        /// <param name="userRolePermissions">The user role permissions.</param>
        public void InitializeRolePermissions(
            ArrayOf<RolePermissionType> rolePermissions,
            ArrayOf<RolePermissionType> userRolePermissions)
        {
            NodeStateSecurityData? data = rolePermissions.IsNull && userRolePermissions.IsNull
                ? Volatile.Read(ref m_securityData)
                : GetOrCreateSecurityData();
            if (data != null)
            {
                data.RolePermissions = rolePermissions;
                data.UserRolePermissions = userRolePermissions;
            }
        }

        /// <summary>
        /// Changes when role-permission attributes change, or when node management changes
        /// verdicts that no node instance's <see cref="PermissionVersion"/> covers.
        /// Cached permission verdicts use this version without retaining every resolved node.
        /// </summary>
        internal static long RolePermissionsVersion => IntPtr.Size == 8
            ? Volatile.Read(ref s_rolePermissionsVersion)
            : Interlocked.Read(ref s_rolePermissionsVersion);

        /// <summary>
        /// Retires every cached permission verdict of the process, for node-management operations
        /// whose effect on verdicts is not limited to the instances they remove.
        /// </summary>
        internal static void InvalidateRolePermissionsCache()
        {
            Interlocked.Increment(ref s_rolePermissionsVersion);
        }

        private static long s_rolePermissionsVersion;

        /// <summary>
        /// Changes whenever node management adds or removes a node of the address space, a node
        /// manager registers or replaces a node, and whenever a node is marked deleted.
        /// </summary>
        /// <remarks>
        /// Event permission verdicts check the event type's NodeId, which can resolve to a
        /// node of any class and passes the role check while it is unknown. They keep no
        /// instance of it, so they use this version: adding or removing any node retires them.
        /// Verdicts of data-change and sampled items are kept per instance and ignore it.
        /// </remarks>
        internal static long AddressSpaceVersion => IntPtr.Size == 8
            ? Volatile.Read(ref s_addressSpaceVersion)
            : Interlocked.Read(ref s_addressSpaceVersion);

        /// <summary>
        /// Advances <see cref="AddressSpaceVersion"/> after node management changed which
        /// node a NodeId resolves to.
        /// </summary>
        internal static void InvalidateAddressSpaceVersion()
        {
            Interlocked.Increment(ref s_addressSpaceVersion);
        }

        private static long s_addressSpaceVersion;

        /// <summary>
        /// Changes when this node instance leaves the address space, so that a permission
        /// verdict cached for it is computed again although no role-permission attribute changed.
        /// </summary>
        /// <remarks>
        /// A permission check resolves the NodeId of the checked node, so once the node is
        /// removed the check no longer sees the instance a cached verdict was computed for.
        /// Verdicts are kept per instance, so moving this version, rather than
        /// <see cref="RolePermissionsVersion"/>, retires only the verdicts of this node: the
        /// verdicts of every other node stay cached across node management.
        /// </remarks>
        internal long PermissionVersion
        {
            get
            {
                NodeStateSecurityData? data = Volatile.Read(ref m_securityData);
                if (data is null)
                {
                    return 0;
                }
                return IntPtr.Size == 8
                    ? Volatile.Read(ref data.PermissionVersion)
                    : Interlocked.Read(ref data.PermissionVersion);
            }
        }

        /// <summary>
        /// Retires every permission verdict cached for this node instance (see
        /// <see cref="PermissionVersion"/>). Marking the node deleted calls it.
        /// </summary>
        /// <remarks>
        /// <see cref="AddressSpaceVersion"/> moves first: a reader that sees the moved
        /// <see cref="PermissionVersion"/> then also sees the moved address space version, so
        /// it can tell that the instance it looked up may have been removed meanwhile.
        /// </remarks>
        internal void InvalidatePermissionVerdicts()
        {
            InvalidateAddressSpaceVersion();
            Interlocked.Increment(ref GetOrCreateSecurityData().PermissionVersion);
        }

        private void SetAccessRestrictions(AccessRestrictionType? value)
        {
            NodeStateSecurityData? data = value.HasValue
                ? GetOrCreateSecurityData()
                : Volatile.Read(ref m_securityData);
            data?.AccessRestrictions = value;
        }

        /// <summary>
        /// Stores the notifier relationship to another node.
        /// </summary>
        public class Notifier
        {
            /// <summary>
            /// The node state.
            /// </summary>
            public NodeState? Node;

            /// <summary>
            /// The reference type id.
            /// </summary>
            public NodeId ReferenceTypeId;

            /// <summary>
            /// Whether the reference direction is inverse.
            /// </summary>
            public bool IsInverse;
        }

        /// <summary>
        /// A list of children of the node.
        /// </summary>
        protected List<BaseInstanceState>? m_children;

        /// <summary>
        /// Children lists with at least this many entries are searched by browse name
        /// through a <see cref="ChildNameIndex"/> instead of a linear scan.
        /// </summary>
        private const int kChildNameIndexThreshold = 64;

        /// <summary>
        /// Browse name indexes of large children lists. Kept outside the node so that
        /// nodes with few children do not pay for the index.
        /// </summary>
        private static readonly ConditionalWeakTable<List<BaseInstanceState>, ChildNameIndex> s_childNameIndexes = new();

        /// <summary>
        /// Indicates what has changed in the node.
        /// </summary>
        protected NodeStateChangeMasks m_changeMasks;

        private bool m_initializedFromSource;

        /// <summary>
        /// The executor for complete Value-write operations, when one is bound.
        /// </summary>
        private NodeWriteOperationExecutor? m_writeOperationExecutor;

        /// <summary>
        /// The middleware of the node; replaced, never changed in place.
        /// </summary>
        private AttributeMiddleware[]? m_middleware;

        /// <summary>
        /// Whether asynchronous mask clearing must retain notification admission for this node's lifetime.
        /// </summary>
        private int m_asynchronousChangeMaskNotifications;

        /// <summary>
        /// Lazily published; see <see cref="GetOrCreateNotifiersLock"/>.
        /// </summary>
        private Lock? m_notifiersLock;

        private readonly Lock m_referencesLock = new();

        /// <summary>
        /// Lazily published; see <see cref="GetOrCreateChildrenLock"/>. Leaf nodes never
        /// add a child, so most nodes of a large address space never allocate it.
        /// </summary>
        /// <remarks>
        /// Invariant: <see cref="m_children"/> is only ever assigned a list after this lock
        /// was published. A reader that finds no lock may therefore treat the node as
        /// having no children without taking any lock.
        /// </remarks>
        private Lock? m_childrenLock;
        private NodeAdditionGate m_childAttachments;

        /// <summary>
        /// Lazily published; see <see cref="GetOrCreateBrowseLock"/>.
        /// </summary>
        private Lock? m_browseLock;

        private NodeId m_nodeId;
        private QualifiedName m_browseName;
        private LocalizedText m_displayName;
        private LocalizedText m_description;
        private AttributeWriteMask m_writeMask;
        private AttributeWriteMask m_userWriteMask;
        private NodeStateSecurityData? m_securityData;
        private int m_areEventsMonitored;
        private List<Notifier>? m_notifiers;
        private NodeStateDesignMetadata? m_designMetadata;

        /// <summary>
        /// Published once and retained after resets so concurrent writers use the same storage.
        /// </summary>
        private sealed class NodeStateSecurityData
        {
            public ArrayOf<RolePermissionType> RolePermissions;
            public ArrayOf<RolePermissionType> UserRolePermissions;
            public AccessRestrictionType? AccessRestrictions;
            public long PermissionVersion;
        }

        private sealed class NodeStateDesignMetadata
        {
            public XmlElement[]? Extensions;
            public IList<string>? Categories;
            public Export.ReleaseStatus ReleaseStatus;
            public string? Specification;
            public string? NodeSetDocumentation;
            public bool DesignToolOnly;
        }
    }

    /// <summary>
    /// Indicates what has changed in a node.
    /// </summary>
    [Flags]
    public enum NodeStateChangeMasks
    {
        /// <summary>
        /// None has changed
        /// </summary>
        None = 0x00,

        /// <summary>
        /// One or more children have been added, removed or replaced.
        /// </summary>
        Children = 0x01,

        /// <summary>
        /// One or more references have been added or removed.
        /// </summary>
        References = 0x02,

        /// <summary>
        /// The value attribute has changed.
        /// </summary>
        Value = 0x04,

        /// <summary>
        /// One or more non-value attribute has changed.
        /// </summary>
        NonValue = 0x08,

        /// <summary>
        /// The node has been deleted.
        /// </summary>
        Deleted = 0x10,

        /// <summary>
        /// The RolePermissions or UserRolePermissions attribute has changed.
        /// This is a subset of <see cref="NonValue"/> and is set in addition to it.
        /// </summary>
        RolePermissions = 0x20
    }

    /// <summary>
    /// Used to validate a node.
    /// </summary>
    public delegate bool NodeStateValidateHandler(ISystemContext context, NodeState node);

    /// <summary>
    /// Used to receive notifications when a non-value attribute is read or written.
    /// </summary>
    public delegate void NodeStateChangedHandler(
        ISystemContext context,
        NodeState node,
        NodeStateChangeMasks changes);

    /// <summary>
    /// Asynchronous counterpart of <see cref="NodeStateChangedHandler"/>, invoked by
    /// <see cref="NodeState.ClearChangeMasksAsync"/> so a sink can perform asynchronous work
    /// (for example an asynchronous attribute read) without blocking the caller.
    /// </summary>
    public delegate ValueTask NodeStateChangedAsyncHandler(
        ISystemContext context,
        NodeState node,
        NodeStateChangeMasks changes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Used to receive notifications when a reference get added to the node
    /// </summary>
    public delegate void NodeStateReferenceAdded(
        NodeState node,
        NodeId referenceTypeId,
        bool isInverse,
        ExpandedNodeId targetId);

    /// <summary>
    /// Used to receive notifications when a reference get removed to the node
    /// </summary>
    public delegate void NodeStateReferenceRemoved(
        NodeState node,
        NodeId referenceTypeId,
        bool isInverse,
        ExpandedNodeId targetId);

    /// <summary>
    /// Used to receive notifications when a node produces an event.
    /// </summary>
    public delegate void NodeStateReportEventHandler(
        ISystemContext context,
        NodeState node,
        IFilterTarget e);

    /// <summary>
    /// Asynchronous counterpart of <see cref="NodeStateReportEventHandler"/>, invoked by
    /// <see cref="NodeState.ReportEventAsync"/> so a sink can enqueue the event without
    /// blocking the caller.
    /// </summary>
    public delegate ValueTask NodeStateReportEventAsyncHandler(
        ISystemContext context,
        NodeState node,
        IFilterTarget e,
        CancellationToken cancellationToken);

    /// <summary>
    /// Used to receive notifications when a node needs to refresh its conditions.
    /// </summary>
    public delegate void NodeStateConditionRefreshEventHandler(
        ISystemContext context,
        NodeState node,
        List<IFilterTarget> events);

    /// <summary>
    /// Used to receive notifications when a node browser is created.
    /// </summary>
    public delegate NodeBrowser NodeStateCreateBrowserEventHandler(
        ISystemContext context,
        NodeState node,
        ViewDescription? view,
        NodeId referenceType,
        bool includeSubtypes,
        BrowseDirection browseDirection,
        QualifiedName browseName,
        IEnumerable<IReference>? additionalReferences,
        bool internalOnly);

    /// <summary>
    /// Used to receive notifications when a node is browsed.
    /// </summary>
    public delegate void NodeStatePopulateBrowserEventHandler(
        ISystemContext context,
        NodeState node,
        NodeBrowser browser);

    /// <summary>
    /// Used to receive notifications when a non-value attribute is read or written.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public delegate ServiceResult NodeAttributeEventHandler<T>(
        ISystemContext context,
        NodeState node,
        ref T value);

    /// <summary>
    /// The result of a Value write by a <see cref="VariableValueSource"/>.
    /// </summary>
    /// <param name="Result">Operation result.</param>
    public readonly record struct AttributeWriteResult(
        ServiceResult Result)
    {
        /// <summary>
        /// Gets whether the source or an external publisher owns updates to the stored value,
        /// quality, source timestamp and value-change mask after a successful write.
        /// </summary>
        /// <remarks>
        /// The default is false: the variable stores the written value. When true, the
        /// write returns <see cref="Result"/> without updating the stored value. Access, type,
        /// status and timestamp validation still apply. For indexed writes, the source
        /// remains responsible for applying the requested range to its authoritative data.
        /// </remarks>
        public bool SuppressCacheUpdate { get; init; }

        /// <summary>
        /// Gets the value the variable stores instead of the written one, or <c>null</c> to
        /// store the written value. Ignored with <see cref="SuppressCacheUpdate"/>.
        /// </summary>
        public Variant? ValueToStore { get; init; }

        /// <summary>
        /// Gets the status code the variable stores instead of the written one.
        /// </summary>
        internal StatusCode? StatusCodeToStore { get; init; }

        /// <summary>
        /// Gets the source timestamp the variable stores instead of the written one.
        /// </summary>
        internal DateTimeUtc? TimestampToStore { get; init; }

        /// <summary>
        /// Gets whether the native core owns an ordinary cache write, including copying and range rejection.
        /// </summary>
        internal bool UseOrdinaryCacheWrite { get; init; }

        /// <summary>
        /// Gets the mandatory dependent-state update run after an ordinary cache commit, outside its lock.
        /// Exceptions report a failed operation without rolling back the committed cache.
        /// </summary>
        internal Action? AfterOrdinaryCacheCommit { get; init; }

        /// <summary>
        /// A write result.
        /// </summary>
        /// <param name="result">The operation result.</param>
        public static implicit operator AttributeWriteResult(ServiceResult result)
        {
            return new AttributeWriteResult(result);
        }

        /// <summary>
        /// A write result.
        /// </summary>
        /// <param name="statusCode">The operation result.</param>
        public static implicit operator AttributeWriteResult(StatusCode statusCode)
        {
            return new AttributeWriteResult(new ServiceResult(statusCode));
        }
    }

    /// <summary>
    /// Stores a reference from a node in the instance hierarchy.
    /// </summary>
    public class NodeStateHierarchyReference
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="NodeStateHierarchyReference"/> class.
        /// </summary>
        /// <param name="sourcePath">The path to the source node.</param>
        /// <param name="reference">The reference.</param>
        public NodeStateHierarchyReference(string sourcePath, IReference reference)
        {
            SourcePath = sourcePath;
            ReferenceTypeId = reference.ReferenceTypeId;
            IsInverse = reference.IsInverse;
            TargetPath = null;
            TargetId = reference.TargetId;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="NodeStateHierarchyReference"/> class.
        /// </summary>
        /// <param name="sourcePath">The path to the source node.</param>
        /// <param name="targetPath">The path to the target node.</param>
        /// <param name="reference">The reference.</param>
        public NodeStateHierarchyReference(
            string sourcePath,
            string targetPath,
            IReference reference)
        {
            SourcePath = sourcePath;
            ReferenceTypeId = reference.ReferenceTypeId;
            IsInverse = reference.IsInverse;
            TargetPath = targetPath;
        }

        /// <summary>
        /// Gets the path to the source node.
        /// </summary>
        /// <value>The source path.</value>
        public string SourcePath { get; }

        /// <summary>
        /// Gets the identifier for the reference type.
        /// </summary>
        /// <value>The reference type id.</value>
        public NodeId ReferenceTypeId { get; }

        /// <summary>
        /// Gets a value indicating whether the reference is an inverse reference.
        /// </summary>
        /// <value>
        /// <c>true</c> if this is an inverse reference; otherwise, <c>false</c>.
        /// </value>
        public bool IsInverse { get; }

        /// <summary>
        /// Gets the identifier for the target node.
        /// </summary>
        /// <value>The target id.</value>
        /// <remarks>Only one of TargetId or TargetPath is specified.</remarks>
        public ExpandedNodeId TargetId { get; }

        /// <summary>
        /// Gets the path to the target node.
        /// </summary>
        /// <value>The target path.</value>
        /// <remarks>Only one of TargetId or TargetPath is specified.</remarks>
        public string? TargetPath { get; }
    }

    /// <summary>
    /// A delegate which creates a new node.
    /// </summary>
    /// <param name="parent">The parent of the node.</param>
    /// <returns>The new node.</returns>
    public delegate NodeState NodeStateConstructDelegate(NodeState parent);
}
