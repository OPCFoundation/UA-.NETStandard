// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua
{
    /// <summary>
    /// A lightweight snapshot of an instance node.
    /// </summary>
    public class InstanceStateSnapshot : IFilterTarget
    {
        /// <summary>
        /// Gets or sets a handled associated with the snapshot.
        /// </summary>
        /// <value>The handle.</value>
        public object? Handle { get; set; }

        /// <summary>
        /// Gets the condition EventId captured with the snapshot.
        /// </summary>
        internal ByteString ConditionEventId { get; private set; }

        /// <summary>
        /// Gets the condition method state captured before publication.
        /// </summary>
        internal ConditionState.ReportedConditionEvent? ConditionEvent { get; private set; }

        /// <summary>
        /// Initializes the snapshot from an instance.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="state">The state.</param>
        /// <remarks>
        /// Serialize initialization with mutations of the source state. Condition EventId and method state
        /// are captured together so publication may occur after releasing the caller's serialization gate.
        /// Do not change the snapshot's EventId or Handle after initialization.
        /// </remarks>
        public void Initialize(ISystemContext context, BaseInstanceState state)
        {
            m_typeDefinitionId = state.TypeDefinitionId;
            m_snapshot = CreateChildNode(context, state);
            m_valueSize = kNotEstimated;
            Handle = state;
            ConditionEventId = default;
            ConditionEvent = null;
            if (state is ConditionState condition)
            {
                (ConditionEventId, ConditionEvent) = condition.CaptureReportedEvent();
            }
        }

        /// <summary>
        /// Sets the value for a child. Adds it if it does not already exist.
        /// </summary>
        /// <param name="browseName">The BrowseName.</param>
        /// <param name="nodeClass">The node class.</param>
        /// <param name="value">The value.</param>
        public void SetChildValue(QualifiedName browseName, NodeClass nodeClass, Variant value)
        {
            SetChildValue(m_snapshot, browseName, nodeClass, value);
            m_valueSize = kNotEstimated;
        }

        /// <summary>
        /// Estimates the memory held by the values of the snapshot. The values are visited
        /// once, also when the snapshot is queued for many monitored items.
        /// </summary>
        internal int EstimateValueSize()
        {
            int size = m_valueSize;
            if (size == kNotEstimated)
            {
                size = (int)Math.Min(int.MaxValue, EstimateValueSize(m_snapshot));
                m_valueSize = size;
            }
            return size;
        }

        /// <summary>
        /// Whether the snapshot holds the same instance as a value.
        /// </summary>
        /// <param name="reference">The <see cref="Variant.StoredReference"/> of the value.</param>
        /// <param name="buffer">The array the value is a view of, to find other views of it as well.</param>
        internal bool HoldsValue(object reference, object? buffer)
        {
            return HoldsValue(m_snapshot, reference, buffer);
        }

        /// <summary>
        /// Returns true if the snapshort is an instance of the specified type.
        /// </summary>
        /// <param name="context">The context to use when checking the type definition.</param>
        /// <param name="typeDefinitionId">The type of the instance.</param>
        /// <returns>
        /// True if the object is an instance of the specified type.
        /// </returns>
        public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
        {
            return typeDefinitionId.IsNull ||
                context.TypeTree.IsTypeOf(m_typeDefinitionId, typeDefinitionId);
        }

        /// <summary>
        /// Returns the value of the attribute for the specified child.
        /// </summary>
        /// <param name="context">The context to use when evaluating the operand.</param>
        /// <param name="typeDefinitionId">The type of the instance.</param>
        /// <param name="relativePath">The path from the instance to the node which defines the attribute.</param>
        /// <param name="attributeId">The attribute to return.</param>
        /// <param name="indexRange">The sub-set of an array value to return.</param>
        /// <returns>
        /// The attribute value. Returns null if the attribute does not exist.
        /// </returns>
        public Variant GetAttributeValue(
            IFilterContext context,
            NodeId typeDefinitionId,
            ArrayOf<QualifiedName> relativePath,
            uint attributeId,
            NumericRange indexRange)
        {
            if (!typeDefinitionId.IsNull &&
                !context.TypeTree.IsTypeOf(m_typeDefinitionId, typeDefinitionId))
            {
                return default;
            }

            Variant value = GetAttributeValue(m_snapshot, relativePath, 0, attributeId);

            if (!indexRange.IsNull)
            {
                StatusCode error = indexRange.ApplyRange(ref value);

                if (StatusCode.IsBad(error))
                {
                    value = default;
                }
            }

            return value;
        }

        /// <summary>
        /// Stores the key attributes of a child node.
        /// </summary>
        private sealed class ChildNode
        {
            public NodeClass NodeClass { get; set; }
            public NodeId NodeId { get; set; }
            public QualifiedName BrowseName { get; set; }
            public Variant Value { get; set; }
            public List<ChildNode>? Children { get; set; }
        }

        /// <summary>
        /// Sets the value for a child. Adds it if it does not already exist.
        /// </summary>
        /// <param name="node">The node.</param>
        /// <param name="browseName">The BrowseName.</param>
        /// <param name="nodeClass">The node class.</param>
        /// <param name="value">The value.</param>
        private static void SetChildValue(
            ChildNode node,
            QualifiedName browseName,
            NodeClass nodeClass,
            Variant value)
        {
            ChildNode? child = null;

            if (node.Children != null)
            {
                for (int ii = 0; ii < node.Children.Count; ii++)
                {
                    child = node.Children[ii];

                    if (child.BrowseName == browseName)
                    {
                        break;
                    }

                    child = null;
                }
            }
            else
            {
                node.Children = [];
            }

            if (child == null)
            {
                child = new ChildNode();
                node.Children.Add(child);
            }

            child.BrowseName = browseName;
            child.NodeClass = nodeClass;
            child.Value = value;
        }

        /// <summary>
        /// Creates a snapshot of a node.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="state">The state.</param>
        /// <returns>A snapshot of a node.</returns>
        private ChildNode CreateChildNode(ISystemContext context, BaseInstanceState state)
        {
            var node = new ChildNode
            {
                NodeClass = state.NodeClass,
                NodeId = state.NodeId,
                BrowseName = state.BrowseName
            };

            if (state is BaseVariableState variable && !StatusCode.IsBad(variable.StatusCode))
            {
                node.Value = CoreUtils.Clone(variable.Value);
            }

            if (state is BaseObjectState instance)
            {
                node.Value = instance.NodeId;
            }

            node.Children = CreateChildNodes(context, state);

            return node;
        }

        /// <summary>
        /// Recursively stores the current value for Object and Variable child nodes.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="state">The state.</param>
        /// <returns>The list of the nodes.</returns>
        private List<ChildNode> CreateChildNodes(ISystemContext context, BaseInstanceState state)
        {
            var children = new List<BaseInstanceState>();
            state.GetChildren(context, children);

            var nodes = new List<ChildNode>();

            for (int ii = 0; ii < children.Count; ii++)
            {
                BaseInstanceState child = children[ii];

                if (child == null ||
                    (child.NodeClass != NodeClass.Object && child.NodeClass != NodeClass.Variable))
                {
                    continue;
                }

                ChildNode node = CreateChildNode(context, child);
                nodes.Add(node);
            }

            return nodes;
        }

        /// <summary>
        /// Returns the value of the attribute for the specified child.
        /// </summary>
        /// <param name="node">The node.</param>
        /// <param name="relativePath">The relative path.</param>
        /// <param name="index">The index.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <returns>The value of the attribute for the specified child.</returns>
        private static Variant GetAttributeValue(
            ChildNode node,
            ArrayOf<QualifiedName> relativePath,
            int index,
            uint attributeId)
        {
            if (index >= relativePath.Count)
            {
                if (attributeId == Attributes.NodeId)
                {
                    // Part 4 7.7.4.5: the NodeId attribute, never the Value of a Variable.
                    if (!node.NodeId.IsNull)
                    {
                        return node.NodeId;
                    }

                    // objects added via SetChildValue carry their NodeId as value.
                    return node.NodeClass == NodeClass.Object ? node.Value : Variant.Null;
                }

                if (node.NodeClass == NodeClass.Variable && attributeId == Attributes.Value)
                {
                    return node.Value;
                }

                if (attributeId == Attributes.NodeClass)
                {
                    return Variant.From(node.NodeClass);
                }

                if (attributeId == Attributes.BrowseName)
                {
                    return new Variant(node.BrowseName);
                }

                return Variant.Null;
            }

            if (node.Children == null)
            {
                // leaves added via SetChildValue have no children.
                return Variant.Null;
            }

            for (int ii = 0; ii < node.Children.Count; ii++)
            {
                if (node.Children[ii].BrowseName == relativePath[index])
                {
                    return GetAttributeValue(
                        node.Children[ii],
                        relativePath,
                        index + 1,
                        attributeId);
                }
            }

            return Variant.Null;
        }

        private static long EstimateValueSize(ChildNode node)
        {
            long size = RetainedSizeEncoder.Estimate(node.Value);
            if (node.Children != null)
            {
                foreach (ChildNode child in node.Children)
                {
                    size += EstimateValueSize(child);
                }
            }
            return size;
        }

        private static bool HoldsValue(ChildNode node, object reference, object? buffer)
        {
            if (ReferenceEquals(node.Value.StoredReference, reference) ||
                (buffer != null && ReferenceEquals(RetainedSizeEncoder.BufferOf(node.Value), buffer)))
            {
                return true;
            }
            if (node.Children != null)
            {
                foreach (ChildNode child in node.Children)
                {
                    if (HoldsValue(child, reference, buffer))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private const int kNotEstimated = -1;
        private NodeId m_typeDefinitionId;
        private ChildNode m_snapshot = null!;
        private volatile int m_valueSize = kNotEstimated;
    }
}
