// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// An <see cref="IEncodeable"/> that exposes its active value-bearing fields without reflection.
    /// </summary>
    /// <remarks>
    /// Generated implementations visit Variants, DataValues, ExtensionObjects and child encodeables
    /// present on the wire. Primitive fields, absent optional fields and inactive union arms are skipped.
    /// </remarks>
    public interface IVisitableEncodeable : IEncodeable
    {
        /// <summary>
        /// Visits fields in wire order, storing the replacements returned by the visitor.
        /// The visitor controls descent into child encodeables.
        /// </summary>
        /// <param name="visitor">The visitor to apply to each present field or element.</param>
        void VisitFields(IEncodeableVisitor visitor);
    }

    /// <summary>
    /// Visits a field or an element exposed by an <see cref="IVisitableEncodeable"/> in flattened wire order.
    /// Field names are the serialized names, not necessarily the CLR property names.
    /// </summary>
    public interface IEncodeableVisitor
    {
        /// <summary>
        /// Visits a Variant, including any nested encodeable values it contains.
        /// </summary>
        /// <param name="fieldName">The serialized name of the containing field.</param>
        /// <param name="value">The current Variant at this position.</param>
        /// <returns>The original Variant or its replacement, preserving the field's rank and dimensions.</returns>
        Variant VisitVariant(string fieldName, Variant value);

        /// <summary>
        /// Visits a DataValue and its wrapped Variant.
        /// </summary>
        /// <param name="fieldName">The serialized name of the containing field.</param>
        /// <param name="value">The current value, including its status and timestamps.</param>
        /// <returns>The DataValue to store at this position, including any replacement payload.</returns>
        DataValue VisitDataValue(string fieldName, in DataValue value);

        /// <summary>
        /// Visits an encoded body or a previously decoded structure.
        /// </summary>
        /// <param name="fieldName">The serialized name of the containing field.</param>
        /// <param name="value">The ExtensionObject at this position, which can be null or bodyless.</param>
        /// <returns>The original envelope or the replacement to store in the field or element.</returns>
        ExtensionObject VisitExtensionObject(string fieldName, ExtensionObject value);

        /// <summary>
        /// Visits a non-null child. Changes to a boxed structure are written back
        /// when this call returns.
        /// </summary>
        /// <param name="fieldName">The serialized name of the containing field.</param>
        /// <param name="value">The child instance whose fields the visitor may inspect or update in place.</param>
        void VisitEncodeable(string fieldName, IEncodeable value);
    }

    /// <summary>
    /// Lets the client track wire positions without formatting a field name for every
    /// primitive element, or allocating replacement arrays during the inspection pass.
    /// </summary>
    internal interface IEncodeableInspection
    {
        /// <summary>
        /// Gets or sets the position of the element being visited in wire order.
        /// </summary>
        /// <value>The zero-based flattened array or matrix index, or -1 for a scalar.</value>
        int ElementIndex { get; set; }

        /// <summary>
        /// Gets whether traversal should inspect elements without writing replacements.
        /// </summary>
        /// <value><see langword="true"/> to reuse the original storage; otherwise, apply the visitor's results.</value>
        bool InspectOnly { get; }
    }

    /// <summary>
    /// Checks that a base codec without a traversal helper did not capture inaccessible values.
    /// Generated derived types take this snapshot immediately before calling the base decoder.
    /// </summary>
    public readonly ref struct BaseFieldCaptureGuard
    {
        /// <summary>
        /// Records the nested capture count for retained decoding. Ordinary decoding needs no check.
        /// </summary>
        /// <param name="decoder">The decoder positioned at the start of the inherited fields.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="decoder"/> compares equal to <see langword="null"/>.
        /// </exception>
        public BaseFieldCaptureGuard(IDecoder decoder)
        {
            if (decoder == null)
            {
                throw new ArgumentNullException(nameof(decoder));
            }
            m_context = decoder.Context is ServiceMessageContext { IsRetainedDecode: true } context ? context : null;
            m_before = m_context?.CapturedNestedBodies ?? 0;
        }

        /// <summary>
        /// Checks the inherited fields before the derived decoder reads its own fields.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The base decoder captured a body the derived visitor cannot reach.
        /// </exception>
        public void Validate()
        {
            if (m_context != null && m_context.CapturedNestedBodies != m_before)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The base codec captured a field without a traversal helper. Regenerate the base type.");
            }
        }

        private readonly ServiceMessageContext? m_context;
        private readonly int m_before;
    }

    /// <summary>
    /// Typed helpers shared by generated implementations of <see cref="IVisitableEncodeable"/>.
    /// </summary>
    public static class EncodeableTraversal
    {
        /// <summary>
        /// Visits a child, retaining the same box for the call and the write-back.
        /// </summary>
        /// <typeparam name="T">The declared encodeable type.</typeparam>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="fieldName"/> is <see langword="null"/>;
        /// <paramref name="visitor"/> is <see langword="null"/>.
        /// </exception>
        public static T VisitEncodeable<T>(IEncodeableVisitor visitor, string fieldName, T value)
            where T : IEncodeable?
        {
            if (visitor is null)
            {
                throw new ArgumentNullException(nameof(visitor));
            }
            if (fieldName is null)
            {
                throw new ArgumentNullException(nameof(fieldName));
            }
            IEncodeable? child = value;
            if (child is null)
            {
                return value;
            }
            visitor.VisitEncodeable(fieldName, child);
            return (T)child;
        }

        /// <summary>
        /// Visits a one-dimensional field without writing through its read-only storage.
        /// </summary>
        /// <typeparam name="T">The field element type.</typeparam>
        public static ArrayOf<T> VisitArray<T>(
            IEncodeableVisitor visitor,
            string fieldName,
            ArrayOf<T> values,
            Func<IEncodeableVisitor, string, T, T> visit)
        {
            T[]? result = VisitElements(visitor, fieldName, values.Span, visit);
            return result is null ? values : new ArrayOf<T>(result);
        }

        /// <summary>
        /// Visits a matrix without changing its rank, dimensions or null state.
        /// </summary>
        /// <typeparam name="T">The field element type.</typeparam>
        public static MatrixOf<T> VisitMatrix<T>(
            IEncodeableVisitor visitor,
            string fieldName,
            MatrixOf<T> values,
            Func<IEncodeableVisitor, string, T, T> visit)
        {
            T[]? result = VisitElements(visitor, fieldName, values.Span, visit);
            return result is null ? values : new MatrixOf<T>(result, values.Dimensions);
        }

        private static T[]? VisitElements<T>(
            IEncodeableVisitor visitor,
            string fieldName,
            ReadOnlySpan<T> values,
            Func<IEncodeableVisitor, string, T, T> visit)
        {
            if (visitor is null)
            {
                throw new ArgumentNullException(nameof(visitor));
            }
            if (fieldName is null)
            {
                throw new ArgumentNullException(nameof(fieldName));
            }
            if (visit is null)
            {
                throw new ArgumentNullException(nameof(visit));
            }

            // Encodeable classes are visited in place. Value equality cannot detect a
            // representation change (e.g. a raw body replaced by its decoded value).
            T[]? result = null;
            var inspection = visitor as IEncodeableInspection;
            for (int i = 0; i < values.Length; i++)
            {
                if (inspection != null)
                {
                    inspection.ElementIndex = i;
                }
                T item = visit(visitor, fieldName, values[i]);
                if (inspection != null)
                {
                    inspection.ElementIndex = -1;
                    if (inspection.InspectOnly)
                    {
                        continue;
                    }
                }
                if (result is null)
                {
                    if (default(T) is null && ReferenceEquals(item, values[i]))
                    {
                        continue;
                    }
                    result = new T[values.Length];
                    values[..i].CopyTo(result);
                }
                result[i] = item;
            }
            return result;
        }
    }
}
