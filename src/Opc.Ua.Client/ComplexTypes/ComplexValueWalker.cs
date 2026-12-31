// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Visits a private copy of a logical unit in wire order. Each round collects the
    /// next opaque frontier, then replaces it in exactly the same order after discovery.
    /// </summary>
    internal sealed class ComplexValueWalker : IEncodeableVisitor, IEncodeableInspection
    {
        /// <summary>
        /// Creates an operation-local walker, optionally validating an outgoing explicit relay.
        /// </summary>
        internal ComplexValueWalker(ComplexTypeCoordinator owner, bool relay, CapturedBodyBudget? budget = null,
            bool preparingRequest = false)
        {
            m_owner = owner;
            m_relay = relay;
            m_preparingRequest = preparingRequest;
            Budget = budget ?? new CapturedBodyBudget(owner.Options.MaxBodiesPerDelivery);
        }

        /// <inheritdoc/>
        public bool InspectOnly => m_replacements == null;

        /// <inheritdoc/>
        public int ElementIndex { get; set; } = -1;

        /// <summary>
        /// Gets the next frontier of application bodies.
        /// </summary>
        internal List<ExtensionObject> Bodies { get; } = [];

        /// <summary>
        /// Gets the corresponding field paths in the logical unit.
        /// </summary>
        internal List<string> Paths { get; } = [];

        /// <summary>
        /// Gets the aggregate allowance shared with decoders of typed inline fields.
        /// </summary>
        internal CapturedBodyBudget Budget { get; }

        /// <summary>
        /// Gets whether this request forwards an opaque body rather than encoding a typed value.
        /// </summary>
        internal bool HasOpaqueRelay { get; private set; }

        /// <inheritdoc/>
        public void VisitEncodeable(string fieldName, IEncodeable value)
        {
            if (value is not IVisitableEncodeable && value is not IStructure)
            {
                return;
            }
            Enter(fieldName);
            try
            {
                if (value is IVisitableEncodeable visitable)
                {
                    visitable.VisitFields(this);
                }
                else if (value is IStructure structure)
                {
                    IReadOnlyList<IStructureField> fields = structure.GetFields();
                    for (int i = 0; i < fields.Count; i++)
                    {
                        Variant field = structure[i];
                        if (!field.IsNull)
                        {
                            Variant visited = VisitVariant(fields[i].Name ?? fieldName, field);
                            if (m_replacements != null)
                            {
                                structure[i] = visited;
                            }
                        }
                    }
                }
            }
            finally
            {
                m_path.RemoveAt(m_path.Count - 1);
            }
        }

        /// <inheritdoc/>
        public ExtensionObject VisitExtensionObject(string fieldName, ExtensionObject value)
        {
            if (value.TryGetValue(out IEncodeable? child))
            {
                VisitEncodeable(fieldName, child);
                return value;
            }
            if (value.Encoding == ExtensionObjectEncoding.None)
            {
                return value;
            }
            // Caller-supplied bytes have no discovery origin. Only captured values need conversion
            // for an OnDemand write. Validate the remaining opaque values before the first batch.
            if (m_relay || (m_preparingRequest && value.CapturePolicy == null))
            {
                m_owner.ValidateRelay(value);
                HasOpaqueRelay = true;
                return value;
            }
            if (m_replacements != null)
            {
                if (m_position >= m_replacements.Length)
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError,
                        "Invalid application value frontier.");
                }
                return m_replacements[m_position++];
            }
            Paths.Add(FormatPath(fieldName));
            Budget.Charge();
            Bodies.Add(value);
            return value;
        }

        /// <inheritdoc/>
        public DataValue VisitDataValue(string fieldName, in DataValue value)
        {
            if (value.WrappedValue.IsNull)
            {
                return value;
            }
            // Generated clones copy DataValue structs by value. Detach their mutable
            // payloads before the replacement pass writes into nested containers.
            Variant payload = value.WrappedValue;
            if (!InspectOnly &&
                payload.TypeInfo.BuiltInType is BuiltInType.ExtensionObject or BuiltInType.Variant &&
                !(payload.TryGetValue(out ExtensionObject scalar) && scalar.CapturePolicy != null))
            {
                payload = payload.Copy();
            }
            Variant visited = VisitVariant(fieldName, payload);
            return InspectOnly ? value : value.WithWrappedValue(visited);
        }

        /// <inheritdoc/>
        public Variant VisitVariant(string fieldName, Variant value)
        {
            if (value.TypeInfo.BuiltInType is not (BuiltInType.ExtensionObject or BuiltInType.DataValue
                or BuiltInType.Variant))
            {
                return value;
            }
            Enter(fieldName);
            try
            {
                if (value.TryGetValue(out ExtensionObject scalar))
                {
                    ExtensionObject visited = VisitExtensionObject("Body", scalar);
                    return InspectOnly ? value : Variant.From(visited);
                }
                if (value.TryGetValue(out ArrayOf<ExtensionObject> bodies) && !bodies.IsNull)
                {
                    ArrayOf<ExtensionObject> visited = EncodeableTraversal.VisitArray(this, "Body", bodies,
                        static (visitor, name, item) => visitor.VisitExtensionObject(name, item));
                    return InspectOnly ? value : Variant.From(visited);
                }
                if (value.TryGetValue(out MatrixOf<ExtensionObject> matrix) && !matrix.IsNull)
                {
                    MatrixOf<ExtensionObject> visited = EncodeableTraversal.VisitMatrix(this, "Body", matrix,
                        static (visitor, name, item) => visitor.VisitExtensionObject(name, item));
                    return InspectOnly ? value : Variant.From(visited);
                }
                if (value.TryGetValue(out DataValue data))
                {
                    DataValue visited = VisitDataValue("Value", data);
                    return InspectOnly ? value : Variant.From(visited);
                }
                if (value.TryGetValue(out ArrayOf<DataValue> values) && !values.IsNull)
                {
                    ArrayOf<DataValue> visited = EncodeableTraversal.VisitArray(this, "Value", values,
                        static (visitor, name, item) => visitor.VisitDataValue(name, item));
                    return InspectOnly ? value : Variant.From(visited);
                }
                if (value.TryGetValue(out MatrixOf<DataValue> dataMatrix) && !dataMatrix.IsNull)
                {
                    MatrixOf<DataValue> visited = EncodeableTraversal.VisitMatrix(this, "Value", dataMatrix,
                        static (visitor, name, item) => visitor.VisitDataValue(name, item));
                    return InspectOnly ? value : Variant.From(visited);
                }
                if (value.TryGetValue(out ArrayOf<Variant> variants) && !variants.IsNull)
                {
                    ArrayOf<Variant> visited = EncodeableTraversal.VisitArray(this, "Value", variants,
                        static (visitor, name, item) => visitor.VisitVariant(name, item));
                    return InspectOnly ? value : Variant.From(visited);
                }
                if (value.TryGetValue(out MatrixOf<Variant> variantMatrix) && !variantMatrix.IsNull)
                {
                    MatrixOf<Variant> visited = EncodeableTraversal.VisitMatrix(this, "Value", variantMatrix,
                        static (visitor, name, item) => visitor.VisitVariant(name, item));
                    return InspectOnly ? value : Variant.From(visited);
                }
                return value;
            }
            finally
            {
                m_path.RemoveAt(m_path.Count - 1);
            }
        }

        /// <summary>
        /// Visits the unit and either collects or installs the current frontier.
        /// </summary>
        internal void Walk(IEncodeable root, ExtensionObject[]? replacements = null)
        {
            m_replacements = replacements;
            m_position = 0;
            ElementIndex = -1;
            if (replacements == null)
            {
                Bodies.Clear();
                Paths.Clear();
            }
            VisitEncodeable(root.GetType().Name, root);
            if (InspectOnly)
            {
                Budget.CompleteInspection(Bodies.Count);
            }
            if (replacements != null && m_position != replacements.Length)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError, "The application value graph changed.");
            }
        }

        private void Enter(string name)
        {
            if (m_path.Count >= m_owner.MaxNestingLevels)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                    "Complex value traversal exceeded the configured nesting limit.");
            }
            m_path.Add((name, ElementIndex));
            ElementIndex = -1;
        }

        private string FormatPath(string fieldName)
        {
            StringBuilder path = (m_pathBuilder ??= new StringBuilder(64)).Clear();
            foreach ((string name, int index) in m_path)
            {
                path.Append(name);
                if (index >= 0)
                {
                    path.Append('[').Append(index).Append(']');
                }
                path.Append('.');
            }
            path.Append(fieldName);
            if (ElementIndex >= 0)
            {
                path.Append('[').Append(ElementIndex).Append(']');
            }
            return path.ToString();
        }

        private readonly ComplexTypeCoordinator m_owner;
        private readonly bool m_relay;
        private readonly bool m_preparingRequest;
        private readonly List<(string Name, int Index)> m_path = [];
        private StringBuilder? m_pathBuilder;
        private ExtensionObject[]? m_replacements;
        private int m_position;
    }
}
